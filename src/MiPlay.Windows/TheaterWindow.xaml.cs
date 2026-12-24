using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using DLNACast.Core.Models;
using DLNACast.Core.Abstractions;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;
using MiPlay.Windows.ViewModels;
using global::Windows.Graphics;
using WinRT.Interop;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow : Window, Unified.IUnifiedOutputBackend
{
    private readonly DesktopController controller;
    private readonly IAudioSourceCatalog capturePlatform;
    private AudioSourceItem? applicationSource;
    private bool HasInput => applicationSource is not null || SelectedEndpoint is not null;
    private readonly TheaterCastGroup group;
    private readonly string profilePath;
    private readonly SemaphoreSlim playbackGate = new(1, 1);
    private readonly object localGate = new();
    private readonly Dictionary<OutputRow, ActiveRoute> activeRoutes = [];
    private CancellationTokenSource? preview;
    private TaskCompletionSource? previewStopped;
    private CancellationTokenSource? playback;
    private CancellationTokenSource? audition;
    internal Action? OpenSynchronization { get; set; }
    private IDisposable? lease;
    private Task? localFeed;
    private WindowsTheaterLocalOutput? localOutput;
    private MiPlayTheaterPlaybackReference? groupPlaybackReference;
    private string? activeCaptureId;
    private int feedLocal;
    private bool allowLocalToggle, calibrating, closing, updatingLocalToggle;
    private readonly DispatcherTimer signalTimeout = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly DispatcherTimer localTimingLog = new() { Interval = TimeSpan.FromSeconds(2) };
    private long captureGeneration;
    private (long Input, long Drop, long Reopen)? lastCaptureTimingCounts;
    internal FrameworkElement RootElement => Root;

    internal TheaterWindow(DesktopController controller, string profileDirectory, IAudioSourceCatalog capturePlatform)
    {
        this.controller = controller;
        this.capturePlatform = capturePlatform;
        BindCaptureSourceSnapshot(controller.Snapshot);
        group = controller.CreateTheaterCastGroup();
        profilePath = Path.Combine(profileDirectory, "theater.json");
        InitializeComponent();
        InitializeTrackLoudness(profileDirectory);
        ReadSource = ReadProcessedSource;
        UnifiedSystemCapture = ReadProcessedSystemSource;
        UnifiedSceneCapture = (endpoint, scene, notify, route) => WindowsTheaterCapture.ReadSystemSceneAsync(
            endpoint, scene, ProcessTrackLoudness, notify, routePlaybackEndpoint: route);
        LayoutHost.Content = speakerLayout;
        signalTimeout.Tick += (_, _) =>
        {
            signalTimeout.Stop();
            lastReading = null;
            InputFormat.Text = "等待录音端信号";
            ChannelLevels.Text = CaptureDetails.Text = "";
            UpdateInputSummary();
            UpdateChannelSignals();
        };
        localTimingLog.Tick += (_, _) => ReportLocalPlaybackTiming();
        speakerLayout.EditChannel = EditChannel;
        Strength.ValueChanged += (_, _) => OnSurroundChanged();
        surroundSave.Tick += (_, _) => FlushSurroundSettings();
        Title = "MiPlay — 影院音源与处理";
        SystemBackdrop = new MicaBackdrop();
        var handle = WindowNative.GetWindowHandle(this);
        var area = DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(handle), DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min(1250, area.Width - 32);
        var height = Math.Min(920, area.Height - 32);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        AppWindow.Closing += (sender, args) =>
        {
            if (closing) return;
            args.Cancel = true;
            preview?.Cancel();
            sender.Hide();
        };
        group.MembersChanged += OnMembersChanged;
        var saved = Load() ?? new(SurroundMode: TheaterSurroundMode.Automatic);
        RestoreProfile(saved);
        RememberApplied(CurrentProfile());
        dashboardReady = true;
        controller.Changed += OnDiscoveryChanged;
        InitializeUnifiedOutputs();
        UpdateControls();
    }

    private void RestoreProfile(TheaterProfile saved)
    {
        preferredEndpointId = saved.EndpointId;
        networkRows.Clear();
        SpeakerRows.Children.Clear();
        LocalRows.Children.Clear();
        CaptureFormat.SelectedIndex = Enum.IsDefined(saved.CaptureMode) ? (int)saved.CaptureMode : 0;
        var legacyMode = saved.SurroundStrength > 0 ? TheaterSurroundMode.All : TheaterSurroundMode.Original;
        var savedMode = saved.SurroundMode is { } mode && Enum.IsDefined(mode) ? mode : legacyMode;
        Mode.SelectedIndex = (int)savedMode;
        AutoDetection.SelectedIndex = Enum.IsDefined(saved.DetectionMode) ? (int)saved.DetectionMode : 0;
        Strength.Value = saved.SurroundStrength > 0 ? Math.Clamp(saved.SurroundStrength * 100, 1, 100) : 50;
        LoadRoutes(saved);
        RefreshChoices(saved.EndpointId);
    }

    internal void ShowAndActivate()
    {
        if (playback is null && preview is null)
        {
            try { RefreshChoices(SelectedEndpoint?.Id ?? preferredEndpointId); }
            catch (Exception ex) { ShowError(ex.Message); }
        }
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }

    internal async Task CloseAsync()
    {
        closing = true;
        UnbindLoudnessMedia();
        signalTimeout.Stop();
        controller.Changed -= OnDiscoveryChanged;
        controller.Changed -= OnUnifiedDiscoveryChanged;
        group.MembersChanged -= OnMembersChanged;
        try { await StopAsync(); await FlushTrackLoudnessAsync(); }
        finally
        {
            try { await group.DisposeAsync(); }
            finally { Close(); }
        }
    }

    internal async Task StopAsync()
    {
        audition?.Cancel();
        playback?.Cancel();
        await StopInputDetectionAsync();
        await playbackGate.WaitAsync();
        try { await StopPlaybackCoreAsync(); }
        finally { playbackGate.Release(); }
    }

    private async Task StopPlaybackCoreAsync()
    {
        FlushSurroundSettings();
        localTimingLog.Stop();
        Volatile.Write(ref groupPlaybackReference, null);
        playback?.Cancel();
        try
        {
            await group.StopAsync();
            if (localFeed is not null) await localFeed;
        }
        finally
        {
            try
            {
                await Task.WhenAll(activeRoutes.Values.SelectMany(route =>
                    route.Delays.Values.Append(route.Volume).Select(sender => sender.DisposeAsync().AsTask())));
            }
            finally
            {
                activeRoutes.Clear();
                localFeed = null;
                playback?.Dispose();
                playback = null;
                EndTrackLoudnessSession();
                lease?.Dispose();
                lease = null;
                calibrating = allowLocalToggle = false;
                activeCaptureId = null;
                ClearUnifiedPlayback();
                SetLocalOutput(null);
                if (!closing) UpdateControls();
            }
        }
    }

    private TheaterCaptureEndpoint? SelectedEndpoint => Endpoint.SelectedItem as TheaterCaptureEndpoint;
    private TheaterSurroundMode SurroundMode => (TheaterSurroundMode)Math.Max(0, Mode.SelectedIndex);
    private TheaterDetectionMode DetectionMode => (TheaterDetectionMode)Math.Max(0, AutoDetection.SelectedIndex);
    private float SurroundStrength => (float)(Strength.Value / 100);

    private void OnModeChanged(object sender, SelectionChangedEventArgs args)
    {
        OnSurroundChanged();
    }

    private async void OnRefresh(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        Refresh.IsEnabled = false;
        try
        {
            await controller.RefreshAsync();
            while (!closing && controller.Snapshot.Scanning) await Task.Delay(50);
            if (!closing && playback is null && audition is null)
            {
                if (preview is null) RefreshChoices(SelectedEndpoint?.Id);
                else RefreshNetworkChoices();
            }
        }
        finally { if (!closing) Refresh.IsEnabled = playback is null && audition is null; }
    });

    private void OnSave(object sender, RoutedEventArgs args)
    {
        try { SaveProfile(); SetStatus("已应用布局"); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OnStart(object sender, RoutedEventArgs args) => await RunAsync(StartConfiguredAsync);

    internal async Task StartConfiguredAsync()
    {
        Error.IsOpen = false;
        await StopInputDetectionAsync();
        BindCaptureSourceSnapshot(controller.Snapshot);
        if (!HasInput)
        {
            CaptureOptions.IsExpanded = true;
            Endpoint.Focus(FocusState.Programmatic);
            throw new InvalidOperationException("请选择虚拟声卡的录音端。");
        }
        if (HasDraft) SaveProfile();
        lastReading = null;
        var assignments = BuildAssignments(networkRows, null, null, out var rowIds);
        var captureId = applicationSource is null ? SelectedEndpoint?.Id : null;
        var local = LocalEnabled.IsOn ? PrepareLocal(null, captureId) : null;
        var generation = ++captureGeneration;
        processingScene = new(true, SurroundStrength, SurroundMode, detection: DetectionMode);
        try
        {
            await StartAsync(ReadSelectedInput(generation, default),
                assignments, rowIds, local, captureId, true, false);
        }
        catch
        {
            if (playback is null) processingScene = null;
            throw;
        }
    }

    private async void OnCalibration(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        await StopInputDetectionAsync();
        OpenSynchronization?.Invoke();
    });

    private async void OnStop(object sender, RoutedEventArgs args) => await RunAsync(StopAsync);

    private async void OnMeter(object sender, RoutedEventArgs args)
    {
        if (preview is not null) { await StopInputDetectionAsync(); return; }
        await RunAsync(async () =>
        {
            var snapshot = controller.Snapshot;
            BindCaptureSourceSnapshot(snapshot);
            if (UnifiedEditorMode)
                await DetectInputAsync(async token =>
                {
                    await foreach (var block in SelectUnifiedSource(snapshot, Unified.UnifiedPlaybackMode.Cinema, out _)
                        .WithCancellation(token).ConfigureAwait(false)) { }
                });
            else
            {
                if (!HasInput) throw new InvalidOperationException("请选择虚拟声卡的录音端。");
                await DetectInputAsync(DrainPreviewAsync);
            }
        });
    }

    internal async Task DetectInputAsync(Func<CancellationToken, Task> readInput)
    {
        if (closing || preview is not null || playback is not null || audition is not null) return;
        using var cancellation = new CancellationTokenSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        preview = cancellation;
        previewStopped = stopped;
        processingScene = new(true, SurroundStrength, SurroundMode, detection: DetectionMode);
        surroundRecording = null;
        lastReading = null;
        try
        {
            UpdateControls();
            await readInput(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            preview = null;
            previewStopped = null;
            processingScene = null;
            try { if (!closing) UpdateControls(); }
            finally { stopped.TrySetResult(); }
        }
    }

    internal async Task StopInputDetectionAsync()
    {
        var stopped = previewStopped?.Task;
        preview?.Cancel();
        if (stopped is not null) await stopped;
    }

    internal Func<string, float, Action<TheaterCaptureReading>, TheaterCaptureMode, CancellationToken, TheaterSurroundMode,
        IAsyncEnumerable<TheaterAudioBlock>> ReadSource { get; set; } = WindowsTheaterCapture.ReadAsync;

    private IAsyncEnumerable<TheaterAudioBlock> ReadSelectedInput(long generation, CancellationToken token)
    {
        void Notify(TheaterCaptureReading reading) => OnReading(reading, generation);
        return applicationSource is { } source
            ? WindowsTheaterApplicationCapture.ReadProcessedAsync(capturePlatform, source, SurroundStrength, SurroundMode,
                Notify, ProcessTrackLoudness, token, processingScene)
            : ReadSource(SelectedEndpoint!.Id, SurroundStrength, Notify, (TheaterCaptureMode)CaptureFormat.SelectedIndex, token, SurroundMode);
    }

    private async Task DrainPreviewAsync(CancellationToken token)
    {
        await foreach (var _ in ReadSelectedInput(++captureGeneration, token)
            .ConfigureAwait(false)) { }
    }

    private async Task StartAsync(IAsyncEnumerable<TheaterAudioBlock> audio, IReadOnlyList<TheaterSpeakerAssignment> assignments,
        Dictionary<OutputRow, string[]> rowIds, WindowsTheaterLocalOutput? startLocal, string? captureId,
        bool localToggle, bool beat, IReadOnlyList<TheaterStereoMix>? preparedMixes = null, bool suppressMedia = false)
    {
        await playbackGate.WaitAsync();
        var localTransferred = false;
        try
        {
            if (closing || preview is not null) throw new InvalidOperationException("请先结束录音端检测。");
            if (playback is not null) throw new InvalidOperationException("家庭影院已在播放。");
            if (assignments.Count == 0 && startLocal is null && unifiedLocals?.ActiveEndpointIds.Count is not > 0)
                throw new InvalidOperationException(networkRows.Any(row => row.HasDevice)
                    ? "所选音响均离线，刷新设备后重试。" : "请选择至少一个播放目标。");
            lease = controller.BeginTheaterPlayback(suppressMedia || beat || audition is not null);
            playback = new();
            try
            {
                var token = playback.Token;
                activeCaptureId = captureId;
                lastCaptureTimingCounts = default;
                if (!beat && audition is null) BeginTrackLoudnessSession();
                allowLocalToggle = localToggle;
                calibrating = beat;
                var playbackReference = assignments.Count > 0 && !beat && audition is null
                    ? new MiPlayTheaterPlaybackReference() : null;
                Volatile.Write(ref groupPlaybackReference, playbackReference);
                Volatile.Write(ref feedLocal, assignments.Count == 0 ? 1 : 0);
                SetLocalOutput(startLocal);
                localTransferred = true;
                foreach (var (row, ids) in rowIds)
                    activeRoutes.Add(row, new(ids,
                        ids.ToDictionary(id => id, id => new LatestValueSender(120, value => SendGroupValueAsync([id], value, true, token), () => { })),
                        new LatestValueSender(120, value => SendGroupValueAsync(ids, value, false, token), () => { })));
                UpdateControls();
                SetStatus(beat ? "正在准备校准节拍" : audition is not null ? "正在连接试听音响" : "正在准备播放");
                var source = FeedLocalAsync(audio, liveRouting, token);
                if (assignments.Count == 0)
                {
                    localFeed = Task.Run(() => DrainLocalAsync(source, token));
                    if (audition is null) SetStatus(beat ? "正在播放校准节拍 · 电脑音响" : "正在播放 · 电脑音响");
                }
                else
                {
                    await group.StartAsync(source, assignments, controller.GetOnlineTheaterSpeakers(),
                        controller.Snapshot.AudioBitRate, token, preparedMixes, playbackReference);
                    if (playbackReference is not null) localTimingLog.Start();
                }
            }
            catch
            {
                await StopPlaybackCoreAsync();
                throw;
            }
        }
        finally
        {
            if (!localTransferred) startLocal?.Dispose();
            playbackGate.Release();
        }
    }

    private async Task DrainLocalAsync(IAsyncEnumerable<TheaterAudioBlock> audio, CancellationToken token)
    {
        try { await foreach (var _ in audio.WithCancellation(token).ConfigureAwait(false)) { } }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closing || token.IsCancellationRequested) return;
                ShowError(ex.Message);
                _ = StopAsync();
            });
        }
    }

    private async IAsyncEnumerable<TheaterAudioBlock> FeedLocalAsync(
        IAsyncEnumerable<TheaterAudioBlock> audio, TheaterLiveRouting? routing, [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var captured in audio.WithCancellation(token).ConfigureAwait(false))
        {
            var block = routing?.Apply(captured) ?? captured;
            // The network senders may discard audio during their handshake.
            WindowsTheaterLocalOutput? failed = null;
            Exception? failure = null;
            if (Volatile.Read(ref feedLocal) != 0)
            {
                unifiedLocals?.Push(block);
                lock (localGate)
                {
                    try { localOutput?.Push(block); }
                    catch (Exception ex)
                    {
                        failed = localOutput;
                        localOutput = null;
                        failure = ex;
                    }
                }
            }
            if (failure is not null)
            {
                try { failed?.Dispose(); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
                var message = failure.Message;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (closing || token.IsCancellationRequested) return;
                    updatingLocalToggle = true;
                    try { LocalEnabled.IsOn = false; }
                    finally { updatingLocalToggle = false; }
                    ShowError($"电脑音响输出中断。{message}");
                    if (activeRoutes.Count == 0) _ = StopAsync();
                });
            }
            yield return block;
        }
    }

    private WindowsTheaterLocalOutput PrepareLocal(TheaterStereoMix? mix, string? captureId)
    {
        var row = localRow ?? throw new InvalidOperationException("电脑音响设置不可用。");
        if (row.Device.SelectedItem is not OutputChoice { Key: { } id, Online: true } device)
            throw new InvalidOperationException("请选择可用的电脑播放设备。");
        mix ??= row.GetMix();
        ValidateMix(mix, device.Name);
        return new(id, mix, row.EffectiveDelay(controller.Synchronization, MiPlay.Desktop.OutputSynchronization.LocalKey(id)),
            row.VolumePercent, captureId, ReadLocalSyncReference);
    }

    private WindowsTheaterSyncAnchor? ReadLocalSyncReference() =>
        Volatile.Read(ref groupPlaybackReference)?.Latest is { } sample
            ? new(sample.SourceSample, sample.PresentationTimestamp, sample.Epoch, sample.PublishedTimestamp)
                { TrackGeneration = Volatile.Read(ref localSyncTrackGeneration) } : null;

    private void ReportLocalPlaybackTiming()
    {
        if (playback?.IsCancellationRequested != false) return;
        if (unifiedLocals is { } outputs)
        {
            foreach (var id in outputs.ActiveEndpointIds)
                if (outputs.GetSyncDiagnostics(id) is { } reading) LogLocalTiming(id, reading);
        }
        WindowsTheaterLocalOutput? local;
        lock (localGate) local = localOutput;
        if (local?.SyncDiagnostics is { } legacyReading && localRow?.Device.SelectedItem is OutputChoice { Key: { } legacyId })
            LogLocalTiming(legacyId, legacyReading);
    }

    private void LogLocalTiming(string id, WindowsTheaterEndpointSyncDiagnostics reading)
    {
        var timing = FormattableString.Invariant(
            $"endpoint={id};sampleTicks={reading.StopwatchTicks};tickFrequency={Stopwatch.Frequency};sourceSample={reading.PlayedSourceSample:F2};following={reading.FollowingReference};referenceEpoch={reading.ReferenceEpoch}");
        var correction = FormattableString.Invariant(
            $";phaseMs={reading.PhaseErrorMilliseconds:F3};correctionPpm={reading.CorrectionPpm:F1};realignments={reading.CoarseRealignments};lastRealignmentFrames={reading.LastRealignmentFrames};lastRealignmentQuiet={reading.LastRealignmentInQuietAudio}");
        var buffer = FormattableString.Invariant(
            $";bufferedFrames={reading.BufferedFrames};underflows={reading.Underflows};reprimes={reading.Reprimes};discardedFrames={reading.SafetyDiscardedFrames}");
        var configuredDelay = FormattableString.Invariant(
            $";configuredDelayMs={reading.ConfiguredDelayMilliseconds};configuredDelayRevision={reading.ConfiguredDelayRevision};configuredDelayChangeTicks={reading.LastConfiguredDelayChangeTicks}");
        group.ReportLocalPlaybackTiming(timing + correction + buffer + configuredDelay);
    }

    private void SetLocalOutput(WindowsTheaterLocalOutput? next)
    {
        WindowsTheaterLocalOutput? previous;
        lock (localGate)
        {
            previous = localOutput;
            localOutput = next;
        }
        if (!ReferenceEquals(previous, next)) previous?.Dispose();
    }

    private async void OnLocalToggled(object sender, RoutedEventArgs args)
    {
        if (localRow is null) return;
        LocalRows.Visibility = LocalEnabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
        RefreshRoutingPresentation();
        if (updatingLocalToggle || playback is null || !allowLocalToggle) return;
        await RunAsync(async () =>
        {
            if (!LocalEnabled.IsOn)
            {
                SetLocalOutput(null);
                if (activeRoutes.Count == 0) await StopAsync();
                return;
            }
            try { SetLocalOutput(PrepareLocal(null, activeCaptureId)); }
            catch
            {
                updatingLocalToggle = true;
                try { LocalEnabled.IsOn = false; }
                finally { updatingLocalToggle = false; }
                throw;
            }
        });
    }

    private void ApplyDelay(OutputRow row)
    {
        if (playback is null) return;
        var profile = controller.Synchronization;
        if (row.Local && row.SavedDeviceKey is { } key)
        {
            var delay = row.EffectiveDelay(profile, MiPlay.Desktop.OutputSynchronization.LocalKey(key));
            lock (localGate) localOutput?.SetDelay(delay);
        }
        else if (activeRoutes.TryGetValue(row, out var route))
            foreach (var (id, sender) in route.Delays)
                sender.Schedule(row.EffectiveDelay(profile, MiPlay.Desktop.OutputSynchronization.SpeakerKey(id)));
    }

    private void ApplyVolume(OutputRow row)
    {
        if (playback is null) return;
        if (row.Local) { lock (localGate) localOutput?.SetVolume(row.VolumePercent); }
        else if (activeRoutes.TryGetValue(row, out var route)) route.Volume.Schedule(row.VolumePercent);
    }

    private async Task SendGroupValueAsync(string[] ids, int value, bool delay, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        try
        {
            await Task.WhenAll(ids.Select(id => delay
                ? group.SetDelayAsync(id, value, token) : group.SetVolumeAsync(id, value, token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!closing && !token.IsCancellationRequested) ShowError(ex.Message);
            });
        }
    }

    private async Task TestOutputAsync(OutputRow row)
    {
        if (audition is not null || playback is not null || !row.CanAudition) return;
        await StopInputDetectionAsync();
        var testMix = new TheaterStereoMix(
            row.CanAuditionSide(false) ? [TheaterChannel.FrontLeft] : [],
            row.CanAuditionSide(true) ? [TheaterChannel.FrontRight] : []);
        Dictionary<OutputRow, string[]> rows = [];
        var assignments = row.Local ? [] : BuildAssignments([row], row, testMix, out rows);
        var local = row.Local ? PrepareLocal(testMix, SelectedEndpoint?.Id) : null;
        var signal = new TheaterAuditionSignal();
        using var sequence = new CancellationTokenSource();
        audition = sequence;
        var completed = false;
        try
        {
            await StartAsync(signal.ReadAsync(), assignments, rows, local, SelectedEndpoint?.Id, false, false);
            sequence.Token.ThrowIfCancellationRequested();
            var name = row.Choice?.Name ?? "音响";
            foreach (var right in new[] { false, true })
            {
                if (!IsAuditionSideReady(row, right)) continue;
                var side = right ? "右侧" : "左侧";
                row.State.Text = $"正在试听{side}";
                row.State.Visibility = Visibility.Visible;
                SetStatus($"正在试听「{name}」{side}");
                speakerLayout.SetAudition(right ? row.GetMix().Right : row.GetMix().Left);
                signal.SelectSide(right);
                var wait = BaseDelays(row).Max() + row.DelayTrim;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(wait, 0, 2000) + 1250), sequence.Token);
            }
            completed = true;
        }
        finally
        {
            audition = null;
            speakerLayout.SetAudition([]);
            await StopAsync();
            if (completed && !closing) SetStatus($"「{row.Choice?.Name ?? "音响"}」试听结束");
        }
    }

    private bool IsAuditionSideReady(OutputRow row, bool right)
    {
        if (!row.CanAuditionSide(right)) return false;
        if (row.Local) return true;
        if (row.Choice is not { } device) return false;
        return group.Members.Any(member => member.Status.State == DesktopCastState.Casting &&
            (!device.StereoPair || device.Members.Any(side => side.Right == right && side.Id == member.Assignment.SpeakerId)));
    }

    private void OnReading(TheaterCaptureReading reading, long generation)
    {
        var sampledAt = Stopwatch.GetTimestamp();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || generation != captureGeneration || (preview is null && !Casting)) return;
            if (Casting) ReportCaptureTiming(reading, sampledAt);
            signalTimeout.Stop();
            signalTimeout.Start();
            lastReading = reading;
            UpdateInputSummary();
            UpdateChannelSignals();
            InputFormat.Text = $"{reading.Channels.Count} 声道 · {reading.SampleRate:N0} Hz · {reading.BitDepth} 位 · " +
                $"原掩码 0x{(reading.SourceChannelMask ?? reading.ChannelMask):X}" +
                (reading.LayoutAssumed ? $" · 按 0x{reading.ChannelMask:X} 布局解释（设备未声明）" : "");
            ChannelLevels.Text = string.Join("    ", reading.Channels.Zip(reading.Peaks,
                (channel, peak) => $"{ChannelName(channel)} {(peak > .0001f ? $"{20 * Math.Log10(peak):F0} dBFS" : "—")}"));
            var issues = new List<string>(3);
            if (reading.InputDiscontinuityFlags > 0) issues.Add($"输入标记 {reading.InputDiscontinuityFlags}");
            if (reading.DroppedCaptureBlocks > 0) issues.Add($"缓冲丢包 {reading.DroppedCaptureBlocks}");
            if (reading.CaptureReopenAttempts > 0) issues.Add($"采集重开 {reading.CaptureReopenAttempts}");
            var reasons = issues.Count > 0 ? $"（{string.Join("、", issues)}）" : "";
            CaptureDetails.Text = $"采集断续 {reading.Discontinuities}{reasons} · 超满幅样本 {reading.ClippedSamples} · 处理峰值 {reading.MaximumProcessingMilliseconds:F2} ms";
        });
    }

    private void ReportCaptureTiming(TheaterCaptureReading reading, long sampledAt)
    {
        var counts = (reading.InputDiscontinuityFlags, reading.DroppedCaptureBlocks, reading.CaptureReopenAttempts);
        if (lastCaptureTimingCounts == counts && reading.MaximumReadGapMilliseconds < 80 &&
            reading.MaximumDevicePositionGapMilliseconds == 0 && reading.CaptureWaitTimeouts == 0 &&
            reading.WindowProcessingPeakMilliseconds < 20) return;
        lastCaptureTimingCounts = counts;
        var timing = FormattableString.Invariant(
            $"sampleTicks={sampledAt};tickFrequency={Stopwatch.Frequency};readGapMs={reading.MaximumReadGapMilliseconds:F2};deviceGapMs={reading.MaximumDevicePositionGapMilliseconds:F2};waitTimeouts={reading.CaptureWaitTimeouts}");
        var details = FormattableString.Invariant(
            $";inputFlags={reading.InputDiscontinuityFlags};droppedBlocks={reading.DroppedCaptureBlocks};reopens={reading.CaptureReopenAttempts};maxProcessingMs={reading.WindowProcessingPeakMilliseconds:F2};capacityMs={reading.CaptureCapacityMilliseconds:F2};pollMs={reading.CapturePollMilliseconds}");
        group.ReportCaptureTiming(timing + details);
    }

    private static string ChannelName(TheaterChannel channel) => channel switch
    {
        TheaterChannel.FrontLeft => "前左", TheaterChannel.FrontRight => "前右",
        TheaterChannel.FrontCenter => "中置", TheaterChannel.LowFrequency => "低频",
        TheaterChannel.BackLeft => "后左", TheaterChannel.BackRight => "后右",
        TheaterChannel.SideLeft => "侧左", TheaterChannel.SideRight => "侧右", _ => "后中"
    };

    private void OnMembersChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closing || playback is null || playback.IsCancellationRequested) return;
        var members = group.Members;
        var playing = members.Count(member => member.Status.State == DesktopCastState.Casting);
        if (playing > 0) Volatile.Write(ref feedLocal, 1);
        if (audition is not null) return;
        foreach (var (row, route) in activeRoutes)
        {
            var states = members.Where(member => route.SpeakerIds.Contains(member.Assignment.SpeakerId, StringComparer.OrdinalIgnoreCase)).ToArray();
            var missing = row.GetMissingSides(route.SpeakerIds);
            var labels = states.Select(member => $"{member.Name} {member.Status.Message}");
            row.State.Text = string.Join(" · ", missing is null ? labels : labels.Append(missing));
            row.State.Visibility = row.State.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            row.Retry.Visibility = states.Any(member => member.Status.State is DesktopCastState.Error or DesktopCastState.Idle)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        SetStatus($"{(calibrating ? "校准节拍 · " : "")}{playing} / {members.Count} 台网络音响正在播放");
    });

    private void UpdateControls()
    {
        var idle = playback is null && audition is null;
        if (idle && preview is null) signalTimeout.Stop();
        EndpointHint.Text = applicationSource is null ? SelectedEndpoint is null && UnifiedEditorMode
            ? "当前跟随主窗口音频输入。需要采集原生多声道时，可以选择与虚拟播放端配对的录音端。"
            : "把播放器输出到与此录音端配对的虚拟播放端。" :
            $"当前只采集「{applicationSource.DisplayName}」的立体声。选择系统声音可使用下方配置的录音端。";
        Endpoint.IsEnabled = CaptureFormat.IsEnabled = idle && preview is null && applicationSource is null;
        FollowMainSource.IsEnabled = idle && preview is null;
        Refresh.IsEnabled = AddOutput.IsEnabled = idle;
        Mode.IsEnabled = CanAdjustSurround;
        Strength.IsEnabled = CanAdjustSurround && SurroundMode != TheaterSurroundMode.Original;
        Meter.Content = preview is null ? "检测输入" : "停止检测";
        Meter.IsEnabled = idle;
        Stop.IsEnabled = playback is not null || audition is not null || preview is not null;
        Stop.Visibility = Stop.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        Start.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        LocalEnabled.IsEnabled = idle || allowLocalToggle;
        foreach (var row in networkRows)
        {
            var active = activeRoutes.ContainsKey(row);
            row.UpdateControls(idle, active);
            if (allowLocalToggle && row.HasDevice && !active) row.ShowOffline();
        }
        localRow?.UpdateControls(idle, playback is not null && LocalEnabled.IsOn);
        UpdateSynchronizationDelays();
        RefreshRoutingPresentation();
        if (idle) SetStatus("");
        if (UnifiedEditorMode)
        {
            Start.Visibility = Stop.Visibility = LocalEnabled.Visibility = LocalRows.Visibility = Visibility.Collapsed;
            Workspace.Visibility = Coverage.Visibility = Visibility.Collapsed;
            AddOutput.Content = "添加声道配置";
            EmptyOutputs.Text = "在主窗口选择播放设备；这里保存影院声道与处理配置。";
            Readiness.Visibility = Visibility.Collapsed;
        }
    }

    private void SetStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DashboardChanged?.Invoke();
    }

    private async Task RunAsync(Func<Task> operation)
    {
        Error.IsOpen = false;
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closing) ShowError(ex.Message); }
    }

    private void ShowError(string message) { Error.Message = message; Error.IsOpen = true; DashboardChanged?.Invoke(); }

    private sealed record ActiveRoute(string[] SpeakerIds, Dictionary<string, LatestValueSender> Delays, LatestValueSender Volume);
}
