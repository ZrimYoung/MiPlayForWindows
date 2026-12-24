using Microsoft.UI.Xaml;
using MiPlay.Core.Audio;
using MiPlay.Windows.Unified;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    // The scene is retained by capture for the entire session, including non-shared recording inputs.
    private TheaterPlaybackScene? processingScene;
    private readonly DispatcherTimer surroundSave = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool surroundSavePending;
    private bool CanAdjustSurround => audition is null && !calibrating &&
        (playback is null || processingScene is not null);

    private void OnSurroundChanged()
    {
        if (!dashboardReady || closing) return;
        preview?.Cancel();
        if (playback is not null && CanAdjustSurround)
        {
            processingScene!.RequestSurround(SurroundStrength, SurroundMode, DetectionMode);
            surroundSavePending = true;
            surroundSave.Stop();
            surroundSave.Start();
        }
        RefreshRoutingPresentation();
        RefreshDraft();
    }

    private void FlushSurroundSettings()
    {
        surroundSave.Stop();
        if (!surroundSavePending) return;
        surroundSavePending = false;
        try
        {
            // Do not persist unrelated channel-routing edits that have not been applied.
            WriteProfile((appliedProfile ?? CurrentProfile()) with
            {
                SurroundStrength = SurroundStrength,
                SurroundMode = SurroundMode,
                DetectionMode = DetectionMode,
            });
            RefreshDraft();
        }
        catch (Exception ex) { if (!closing) ShowError($"环绕已生效，但保存设置失败：{ex.Message}"); }
    }

    private void UpdateSurroundHint()
    {
        var visible = SurroundMode == TheaterSurroundMode.Automatic;
        DetectionOptions.Visibility = AutoDetection.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        AutoDetection.IsEnabled = visible && CanAdjustSurround;
        DetectionHint.Text = DetectionMode switch
        {
            TheaterDetectionMode.Locked => "根据开头 8 秒有声片段补环绕。整首固定，后续出现的原声可能与合成声叠加。",
            TheaterDetectionMode.Continuous => "持续检查各声道。原生环绕静音超过 5 秒后，可能重新补声。",
            _ => "根据开头 8 秒有声片段补环绕。后续出现原生环绕时让出对应声道，这首歌不再补回。"
        };
        if (visible && DetectionMode != TheaterDetectionMode.Continuous && loudnessMetadataMissing)
            DetectionHint.Text += " 暂无曲目信息，按本次投送判断。";
        SurroundHint.Text = playback is not null && processingScene is not null && CanAdjustSurround
            ? unifiedSession && unifiedMode == UnifiedPlaybackMode.Standard
                ? "环绕设置已保留，切换到家庭影院后生效。音源和采集格式需停止播放后更改。"
                : "声道处理和环绕强度实时生效并自动保存。音源和采集格式需停止播放后更改。"
            : "声道处理和环绕强度可在播放中调整；音源和采集格式需停止播放后更改。";
    }
}
