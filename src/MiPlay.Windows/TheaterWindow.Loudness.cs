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
    private bool updatingLoudness, loudnessReady;
    private bool loudnessMetadataMissing;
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
        if (candidate is null) trackLoudness.SuspendTrack();
        else trackLoudness.UpdateTrack(candidate);
        RefreshLoudnessPresentation();
    }

    private void BeginTrackLoudnessSession()
    {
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
        WindowsTheaterCapture.ReadProcessedAsync(endpoint, strength, ProcessTrackLoudness, notify, format, token, surround);

    private IAsyncEnumerable<TheaterAudioBlock> ReadProcessedSystemSource(string endpoint, float strength,
        Action<TheaterCaptureReading>? notify, TheaterCaptureMode format, CancellationToken token,
        TheaterSurroundMode surround, bool route) => WindowsTheaterCapture.ReadSystemProcessedAsync(
            endpoint, strength, ProcessTrackLoudness, notify, format, token, surround, route);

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
        { LoudnessWarning.Text = "请输入 −18 至 +18 dB，例如 6.0。"; return false; }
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
        LoudnessSummary.Text = !current.Enabled ? "关闭 · 保留原始响度" :
            $"{label} · {current.GainDb:+0.0;-0.0;0.0} dB · 整首固定";
        LoudnessTrackTitle.Text = loudnessMetadataMissing && identified ? "媒体信息暂不可用 · 保持上次固定增益" :
            identified ? current.Title : "暂无曲目信息 · 仅使用固定格式预设";
        var editable = identified && current.Enabled && !loudnessMetadataMissing && audition is null && !calibrating;
        LoudnessKind.IsEnabled = LoudnessGain.IsEnabled = LoudnessApply.IsEnabled = LoudnessEarlier.IsEnabled =
            LoudnessLater.IsEnabled = LoudnessAutomatic.IsEnabled = editable;
        LoudnessForget.IsEnabled = editable && current.HasLearned;
        updatingLoudness = true;
        try { LoudnessKind.SelectedIndex = (int)current.Kind; }
        finally { updatingLoudness = false; }
        var keyChanged = displayedLoudnessKey != current.TrackKey;
        if (replaceDraft || keyChanged || displayedLoudnessGain != current.GainDb && LoudnessGain.FocusState == FocusState.Unfocused)
            LoudnessGain.Text = current.GainDb.ToString("0.0", CultureInfo.CurrentCulture);
        displayedLoudnessKey = current.TrackKey;
        displayedLoudnessGain = current.GainDb;
        var measurement = current.MeasuredLufs is { } measured ? $" · 本次测量 {measured:F1} LUFS" : "";
        var learned = current.LearnedLufs is { } previous ? $" · 已学习 {previous:F1} LUFS" : "";
        var learning = !identified ? "不能记忆单曲" : current.CanLearn ? $"正在学习 {current.LearningSeconds:F0} 秒，增益保持固定" :
            Volatile.Read(ref loudnessCaptureActive) != 0 ? "本次不是完整连续播放，不会覆盖整曲记录" : "完整连续播放一遍后，下一次自动均衡";
        LoudnessDetails.Text = $"输入 {current.RawChannelCount} 声道 · {label}{measurement}{learned}\n{learning}";
        LoudnessWarning.Text = current.ClippedSamples > 0 ? $"增益后有 {current.ClippedSamples:N0} 个样本超出满幅，请降低本曲增益。" :
            loudnessStore.Status.Length > 0 ? loudnessStore.Status :
            "首次预设与手动增益可能超出峰值余量；学习增益会按上次整曲采样峰值保留余量。";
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
