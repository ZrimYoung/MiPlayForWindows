using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Core.Audio;
using MiPlay.Windows.Unified;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    async void IUnifiedOutputBackend.EditChannels(string key)
    {
        try
        {
            var saved = UnifiedSettings(key)?.Mix;
            var original = saved is null || saved.IsDownmix || saved.Left.Count + saved.Right.Count == 0
                ? TheaterStereoMix.DefaultStereo : saved;
            // The token source belongs to one playback run. A late dialog close must never
            // roll back a new run, even when it uses the same device and capture endpoint.
            var session = playback;
            bool SameSession() => !closing && ReferenceEquals(playback, session) && session is { IsCancellationRequested: false };

            var useDefault = new CheckBox { Content = "默认立体声（多声道自动下混）", IsChecked = original.IsDownmix };
            var left = new ChannelPicker("左声道");
            var right = new ChannelPicker("右声道");
            left.Control.Name = "LeftChannelPicker";
            right.Control.Name = "RightChannelPicker";
            // Editing an implicit downmix should start from its audible channels, not silence.
            left.Set(original.Left);
            right.Set(original.Right);
            var hint = new TextBlock { Name = "ChannelPreviewHint", TextWrapping = TextWrapping.Wrap };
            if (ShowUnifiedOwner is { } show) show();
            else ShowAndActivate();
            var dialog = new ContentDialog
            {
                XamlRoot = UnifiedDialogRoot?.Invoke() ?? Root.XamlRoot
                    ?? throw new InvalidOperationException("请先打开主窗口后配置声道。"),
                Title = "配置此设备的影院声道", PrimaryButtonText = "保存", CloseButtonText = "取消",
                Content = new StackPanel { Spacing = 12, Children = { useDefault, Pair(left.Control, right.Control), hint } }
            };

            TheaterStereoMix ReadMix() => useDefault.IsChecked == true
                ? TheaterStereoMix.DefaultStereo : new(left.Get(), right.Get());
            var previewed = false;
            void Restore()
            {
                if (!previewed || !SameSession()) return;
                PreviewChannels(key, original);
                previewed = false;
            }

            void Refresh(bool changed)
            {
                left.Control.IsEnabled = right.Control.IsEnabled = useDefault.IsChecked != true;
                var mix = ReadMix();
                var silent = mix.Left.Count + mix.Right.Count == 0;
                dialog.IsPrimaryButtonEnabled = !silent;
                if (!SameSession() || !CanPreviewChannels(key))
                {
                    hint.Text = silent ? "请至少选择一个声道再保存。" : "保存后，下次使用家庭影院时生效。";
                    return;
                }
                if (changed)
                {
                    previewed = true;
                    PreviewChannels(key, mix);
                }
                hint.Text = silent ? "此设备已临时静音。请至少选择一个声道再保存，或取消以还原。" :
                    changed ? "正在实时试听。音响可能稍有延迟，取消可恢复原声道。" :
                    "勾选后实时试听。取消可恢复原声道。";
            }

            void OnSelectionChanged()
            {
                try { Refresh(changed: true); }
                catch (Exception ex)
                {
                    hint.Text = $"无法实时试听。{ex.Message}";
                    try { Restore(); }
                    catch (Exception restoreError) { hint.Text += $" 恢复原声道失败。{restoreError.Message}"; }
                }
            }

            void OnDefaultChanged(object sender, RoutedEventArgs args) => OnSelectionChanged();

            Refresh(changed: false);
            left.Changed += OnSelectionChanged;
            right.Changed += OnSelectionChanged;
            useDefault.Checked += OnDefaultChanged;
            useDefault.Unchecked += OnDefaultChanged;
            try
            {
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                var mix = ReadMix();
                ValidateMix(mix, "此设备");
                CommitChannels(key, mix, SameSession() ? liveRouting : null);
                previewed = false;
            }
            finally
            {
                left.Changed -= OnSelectionChanged;
                right.Changed -= OnSelectionChanged;
                useDefault.Checked -= OnDefaultChanged;
                useDefault.Unchecked -= OnDefaultChanged;
                Restore();
            }
        }
        catch (Exception ex) { if (!closing) ShowError(ex.Message); }
    }
}
