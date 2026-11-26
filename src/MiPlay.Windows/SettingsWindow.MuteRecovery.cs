using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

public sealed partial class SettingsWindow
{
    private bool updatingMuteRecovery;

    private void RefreshMuteRecovery()
    {
        if (updatingMuteRecovery) return;
        try
        {
            var selected = RecoveryOutput.SelectedItem as RecoverableLocalOutput;
            var outputs = LocalOutputMuteRecovery.GetPendingOutputs();
            RecoveryOutput.ItemsSource = outputs;
            RecoveryOutput.SelectedItem = outputs.FirstOrDefault(output => output.EndpointId == selected?.EndpointId)
                ?? outputs.FirstOrDefault();
            MuteRecoveryCard.Visibility = outputs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or COMException)
        {
            ShowMuteRecoveryError("无法读取上次的音频输出记录。");
        }
    }

    private async void RestoreLocalOutput(object sender, RoutedEventArgs args) => await ResolveLocalOutputAsync(true);

    private async void KeepLocalOutputState(object sender, RoutedEventArgs args) => await ResolveLocalOutputAsync(false);

    private async Task ResolveLocalOutputAsync(bool restoreSound)
    {
        if (updatingMuteRecovery || RecoveryOutput.SelectedItem is not RecoverableLocalOutput output) return;
        updatingMuteRecovery = true;
        RecoveryOutput.IsEnabled = false;
        RecoveryActions.IsHitTestVisible = false;
        MuteRecoveryError.IsOpen = false;
        try
        {
            await Task.Run(() => LocalOutputMuteRecovery.Resolve(output, restoreSound));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or COMException)
        {
            ShowMuteRecoveryError("无法更新此设备的静音状态。确认设备已连接，或停止正在使用它的投放后重试。");
        }
        finally
        {
            RecoveryOutput.IsEnabled = true;
            RecoveryActions.IsHitTestVisible = true;
            updatingMuteRecovery = false;
            RefreshMuteRecovery();
        }
    }

    private void ShowMuteRecoveryError(string message)
    {
        MuteRecoveryError.Message = message;
        MuteRecoveryError.IsOpen = true;
        MuteRecoveryCard.Visibility = Visibility.Visible;
    }
}
