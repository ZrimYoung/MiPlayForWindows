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
            processingScene!.RequestSurround(SurroundStrength, SurroundMode);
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
            });
            RefreshDraft();
        }
        catch (Exception ex) { if (!closing) ShowError($"环绕已生效，但保存设置失败：{ex.Message}"); }
    }

    private void UpdateSurroundHint()
    {
        SurroundHint.Text = playback is not null && processingScene is not null && CanAdjustSurround
            ? unifiedSession && unifiedMode == UnifiedPlaybackMode.Standard
                ? "环绕设置已保留，切换到家庭影院后生效。音源和采集格式需停止播放后更改。"
                : "声道处理和环绕强度实时生效并自动保存。音源和采集格式需停止播放后更改。"
            : "声道处理和环绕强度可在播放中调整；音源和采集格式需停止播放后更改。";
    }
}
