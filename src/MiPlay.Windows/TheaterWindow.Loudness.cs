using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MiPlay.Core.Audio;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;
using MiPlay.Windows.Audio;
using MiPlay.Windows.Media;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    private readonly TrackLoudnessProcessor trackLoudness = new();
    private readonly DispatcherTimer loudnessTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private TrackLoudnessStore loudnessStore = null!;
    private NowPlayingViewModel? loudnessMedia;
    private MediaTrack? surroundRecording;
    private long localSyncTrackGeneration;
    private bool updatingLoudness, loudnessReady;
    private bool loudnessMetadataMissing;
    private bool invalidLoudnessDraft;
    private int loudnessCaptureActive;
    private string? displayedLoudnessKey;
    private double displayedLoudnessGain = double.NaN;
    private long savedLoudnessRevision = -1;
    private Task loudnessSave = Task.CompletedTask;

    private void InitializeTrackLoudness(string directory)
    {
        loudnessStore = new(directory);
        if (loudnessStore.Load() is { } saved) trackLoudness.RestoreState(saved);
        var options = trackLoudness.ExportState().Options;
        updatingLoudness = true;
        try
        {
            LoudnessEnabled.IsOn = options.Enabled;
            SelectDecibels(LoudnessTarget, options.TargetLufs);
            SelectDecibels(StereoPreset, options.StereoPresetDb);
            SelectDecibels(MultichannelPreset, options.MultichannelPresetDb);
            LoudnessKind.SelectedIndex = 0;
        }
        finally { updatingLoudness = false; }
        loudnessReady = true;
        loudnessTimer.Tick += (_, _) => { RefreshLoudnessPresentation(); QueueLoudnessSave(); };
        loudnessTimer.Start();
        RefreshLoudnessPresentation();
    }

    internal void BindLoudnessMedia(NowPlayingViewModel media)
    {
        if (loudnessMedia is not null) loudnessMedia.PropertyChanged -= OnLoudnessMediaChanged;
        loudnessMedia = media;
        media.PropertyChanged += OnLoudnessMediaChanged;
        UpdateLoudnessTrack();
    }

    private void UnbindLoudnessMedia()
    {
        loudnessTimer.Stop();
        if (loudnessMedia is not null) loudnessMedia.PropertyChanged -= OnLoudnessMediaChanged;
    }

    private void OnLoudnessMediaChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Apply assigns the complete presentation before raising its individual notifications.
        if (args.PropertyName is nameof(NowPlayingViewModel.PositionSeconds) or null) UpdateLoudnessTrack();
    }

    private string LoudnessCaptureContext()
    {
        var snapshot = controller.Snapshot;
        if (snapshot.AudioSource is { ProcessId: not null } app)
            return "application:" + app.DisplayName;
        string? systemDefault = null;
        if (activeCaptureId is null && SelectedEndpoint is null && snapshot.FixedOutputDevice is null &&
            snapshot.AudioRoute.Mode != DesktopAudioRouteMode.Virtual)
        {
            try { systemDefault = (capturePlatform as IDesktopAudioPlatform)?.GetDefaultOutputDevice().Id; }
            catch (Exception) { }
        }
        return "endpoint:" + (activeCaptureId ?? SelectedEndpoint?.Id ??
            (snapshot.AudioRoute.Mode == DesktopAudioRouteMode.Virtual ? snapshot.AudioRoute.VirtualEndpointId : null) ??
            snapshot.FixedOutputDevice?.Id ?? systemDefault ?? "default");
    }

    private void UpdateLoudnessTrack()
    {
        if (!loudnessReady || closing || audition is not null || calibrating) return;
        var media = loudnessMedia?.Snapshot;
        var track = media?.Track;
        var candidate = track is null ? null : TrackLoudnessBinding.Create(track.SourceId,
            track.Title, track.Artist, track.Album, track.DurationSeconds, media!.Position, media.Playing, LoudnessCaptureContext());
        loudnessMetadataMissing = candidate is null;
        // The Windows media session can temporarily lose metadata or fill in details later.
        // Neither a seek nor a change to artwork, duration, or the control token starts a new song.
        if (candidate is { Playing: true } && track is not null)
        {
            if (surroundRecording is not { } previous ||
                !MediaSessionPolicy.SameRecording(previous, track with { DurationSeconds = previous.DurationSeconds }))
            {
                if (surroundRecording is not null) Interlocked.Increment(ref localSyncTrackGeneration);
                processingScene?.BeginTrack();
            }
            surroundRecording = track;
        }
        if (candidate is null) trackLoudness.SuspendTrack();
        else trackLoudness.UpdateTrack(candidate);
        RefreshLoudnessPresentation();
    }

    private void BeginTrackLoudnessSession()
    {
        surroundRecording = null;
        trackLoudness.EndSession();
        UpdateLoudnessTrack();
        Volatile.Write(ref loudnessCaptureActive, 1);
    }

    private void EndTrackLoudnessSession()
    {
        Volatile.Write(ref loudnessCaptureActive, 0);
        trackLoudness.EndSession();
        QueueLoudnessSave();
    }

    internal TrackLoudnessProcessor LoudnessProcessor => trackLoudness;

    private TheaterAudioBlock ProcessTrackLoudness(TheaterAudioBlock block) =>
        Volatile.Read(ref loudnessCaptureActive) == 0 ? block : trackLoudness.Process(block);

    private IAsyncEnumerable<TheaterAudioBlock> ReadProcessedSource(string endpoint, float strength,
        Action<TheaterCaptureReading> notify, TheaterCaptureMode format, CancellationToken token, TheaterSurroundMode surround) =>
        WindowsTheaterCapture.ReadProcessedAsync(endpoint, strength, ProcessTrackLoudness, notify, format, token, surround,
            processingScene);

    private IAsyncEnumerable<TheaterAudioBlock> ReadProcessedSystemSource(string endpoint, float strength,
        Action<TheaterCaptureReading>? notify, TheaterCaptureMode format, CancellationToken token,
        TheaterSurroundMode surround, bool route) => WindowsTheaterCapture.ReadSystemProcessedAsync(
            endpoint, strength, ProcessTrackLoudness, notify, format, token, surround, route, processingScene);

    private void OnLoudnessEnabled(object sender, RoutedEventArgs args)
    {
        if (!loudnessReady || updatingLoudness) return;
        trackLoudness.SetOptions(trackLoudness.ExportState().Options with { Enabled = LoudnessEnabled.IsOn });
        RefreshLoudnessPresentation(); QueueLoudnessSave();
    }

    private void OnLoudnessPresetChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!loudnessReady || updatingLoudness) return;
        var options = trackLoudness.ExportState().Options;
        trackLoudness.SetOptions(options with { TargetLufs = Decibels(LoudnessTarget, -18),
            StereoPresetDb = Decibels(StereoPreset, 0), MultichannelPresetDb = Decibels(MultichannelPreset, 6) });
        QueueLoudnessSave();
    }

    private void OnLoudnessKindChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!loudnessReady || updatingLoudness || LoudnessKind.SelectedIndex < 0) return;
        trackLoudness.SetTrackKind((TrackLoudnessKind)LoudnessKind.SelectedIndex);
        RefreshLoudnessPresentation(true); QueueLoudnessSave();
    }

    private void OnLoudnessApply(object sender, RoutedEventArgs args) => CommitLoudnessGain();
    private void OnLoudnessGainEarlier(object sender, RoutedEventArgs args) => AdjustLoudnessGain(-1);
    private void OnLoudnessGainLater(object sender, RoutedEventArgs args) => AdjustLoudnessGain(1);

    private void OnLoudnessGainControlsSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 280;
        Grid.SetRow(LoudnessApply, compact ? 1 : 0);
        Grid.SetColumn(LoudnessApply, compact ? 0 : 3);
        Grid.SetColumnSpan(LoudnessApply, compact ? 4 : 1);
        LoudnessApply.Margin = compact ? new(0, 8, 0, 0) : new(0);
    }

    private void OnLoudnessDefaultsSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var wide = args.NewSize.Width >= 600;
        LoudnessDefaults.RowSpacing = wide ? 0 : 8;
        Grid.SetColumnSpan(LoudnessTarget, wide ? 1 : 3);
        Grid.SetColumnSpan(StereoPreset, wide ? 1 : 3);
        Grid.SetColumnSpan(MultichannelPreset, wide ? 1 : 3);
        Grid.SetRow(StereoPreset, wide ? 0 : 1);
        Grid.SetRow(MultichannelPreset, wide ? 0 : 2);
        Grid.SetColumn(StereoPreset, wide ? 1 : 0);
        Grid.SetColumn(MultichannelPreset, wide ? 2 : 0);
    }

    private void AdjustLoudnessGain(double amount)
    {
        if (trackLoudness.Current.TrackKey is null) return;
        var current = double.TryParse(LoudnessGain.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var draft) &&
            double.IsFinite(draft) ? draft : trackLoudness.Current.GainDb;
        LoudnessGain.Text = Math.Clamp(current + amount, -18, 18).ToString("0.0", CultureInfo.CurrentCulture);
        CommitLoudnessGain();
    }

    internal bool CommitLoudnessGain()
    {
        if (trackLoudness.Current.TrackKey is null) return false;
        if (!double.TryParse(LoudnessGain.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
            !double.IsFinite(value) || value is < -18 or > 18)
        {
            invalidLoudnessDraft = true;
            RefreshLoudnessPresentation();
            return false;
        }
        trackLoudness.SetManualGain(Math.Round(value, 1));
        RefreshLoudnessPresentation(true); QueueLoudnessSave();
        return true;
    }

    private void OnLoudnessGainKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == global::Windows.System.VirtualKey.Enter) { args.Handled = true; CommitLoudnessGain(); }
        else if (args.Key == global::Windows.System.VirtualKey.Escape) { args.Handled = true; RefreshLoudnessPresentation(true); }
    }

    private void OnLoudnessAutomatic(object sender, RoutedEventArgs args)
    { trackLoudness.SetManualGain(null); RefreshLoudnessPresentation(true); QueueLoudnessSave(); }
    private void OnLoudnessForget(object sender, RoutedEventArgs args)
    { trackLoudness.ForgetTrackLearning(); RefreshLoudnessPresentation(); QueueLoudnessSave(); }

    private void RefreshLoudnessPresentation(bool replaceDraft = false)
    {
        if (!loudnessReady) return;
        var current = trackLoudness.Current;
        var identified = current.TrackKey is not null;
        var label = current.GainSource switch { "manual" => "本曲手动", "learned" => "整曲学习", "preset" => "首次预设", _ => "原始音量" };
        LoudnessSummary.Text = !current.Enabled ? "使用原始响度" :
            $"{label} · {current.GainDb:+0.0;-0.0;0.0} dB · 整首固定";
        LoudnessTrackTitle.Text = loudnessMetadataMissing && identified ? "媒体信息暂不可用 · 保持上次固定增益" :
            identified ? current.Title : "暂无曲目信息 · 使用基础增益";
        var editable = identified && current.Enabled && !loudnessMetadataMissing && audition is null && !calibrating;
        LoudnessKind.IsEnabled = LoudnessGain.IsEnabled = LoudnessApply.IsEnabled = LoudnessEarlier.IsEnabled =
            LoudnessLater.IsEnabled = LoudnessAutomatic.IsEnabled = editable;
        LoudnessForget.IsEnabled = editable && current.HasLearned;
        LoudnessAutomatic.Visibility = editable && current.GainSource == "manual" ? Visibility.Visible : Visibility.Collapsed;
        LoudnessForget.Visibility = LoudnessForget.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        updatingLoudness = true;
        try { LoudnessKind.SelectedIndex = (int)current.Kind; }
        finally { updatingLoudness = false; }
        var keyChanged = displayedLoudnessKey != current.TrackKey;
        if (replaceDraft || keyChanged || displayedLoudnessGain != current.GainDb && LoudnessGain.FocusState == FocusState.Unfocused)
        {
            LoudnessGain.Text = current.GainDb.ToString("0.0", CultureInfo.CurrentCulture);
            invalidLoudnessDraft = false;
        }
        displayedLoudnessKey = current.TrackKey;
        displayedLoudnessGain = current.GainDb;
        var learning = identified && !loudnessMetadataMissing && Volatile.Read(ref loudnessCaptureActive) != 0;
        var status = current.CanLearn && learning
            ? $"正在学习 {current.LearningSeconds:F0} 秒" : learning ? "本次播放不计入整曲学习" : "";
        if (current.CanLearn && learning && current.MeasuredLufs is { } measured)
            status += $" · {measured:F1} LUFS";
        if (current.LearnedLufs is { } previous)
            status = status.Length == 0 ? $"已学习 {previous:F1} LUFS" : $"{status} · 已学习 {previous:F1} LUFS";
        LoudnessDetails.Text = status;
        LoudnessDetails.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var warning = editable && invalidLoudnessDraft ? "请输入 −18 至 +18 dB，例如 6.0。" :
            current.Enabled && current.ClippedSamples > 0 ? $"增益后有 {current.ClippedSamples:N0} 个样本超出满幅，请降低本曲增益。" :
            loudnessStore.Status;
        LoudnessWarning.Text = warning;
        LoudnessWarning.Visibility = warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QueueLoudnessSave()
    {
        if (!loudnessReady || !loudnessSave.IsCompleted || savedLoudnessRevision == trackLoudness.Revision) return;
        var revision = trackLoudness.Revision;
        var state = trackLoudness.ExportState();
        loudnessSave = Task.Run(async () =>
        { if (await loudnessStore.SaveAsync(state).ConfigureAwait(false)) Interlocked.Exchange(ref savedLoudnessRevision, revision); });
    }

    private async Task FlushTrackLoudnessAsync()
    {
        await loudnessSave;
        QueueLoudnessSave();
        await loudnessSave;
    }

    private static double Decibels(ComboBox box, double fallback) => box.SelectedItem is ComboBoxItem { Tag: string text } &&
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    private static void SelectDecibels(ComboBox box, double value) => box.SelectedItem = box.Items.OfType<ComboBoxItem>()
        .MinBy(item => Math.Abs(double.Parse((string)item.Tag, CultureInfo.InvariantCulture) - value));
}
