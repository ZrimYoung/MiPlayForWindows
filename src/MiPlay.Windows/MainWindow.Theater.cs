using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MiPlay.Windows;

public sealed partial class MainWindow
{
    private bool switchingTheater;
    private TheaterWindow? cardEditor;

    internal void UpdateTheaterCard(TheaterWindow editor)
    {
        cardEditor = editor;
        OrdinarySourcePane.Visibility = editor.Casting ? Visibility.Collapsed : Visibility.Visible;
        TheaterSummary.Text = editor.RoomSummary;
        TheaterSource.Text = "影院音源 · " + editor.SourceSummary;
        TheaterNotice.Text = editor.DashboardNotice;
        TheaterNotice.Visibility = TheaterNotice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        TheaterToggle.Content = editor.Casting ? "停止影院" : editor.OtherSession ? "试听或同步中" :
            !editor.CanStart ? (editor.HasOutputs ? "检查布局" : "布置影院") : editor.HasOrdinaryCast ? "切换到影院" :
            editor.HasDraft ? "应用并投放" : "开始投放";
        TheaterToggle.IsEnabled = !switchingTheater && !editor.OtherSession;
        TheaterEdit.Visibility = editor.CanStart || editor.Casting || editor.OtherSession ? Visibility.Visible : Visibility.Collapsed;
        viewModel.UpdateCinemaState(editor.Casting, editor.PlayingDevices);
    }

    private async void OnTheaterToggle(object sender, RoutedEventArgs args)
    {
        var editor = application.PrepareTheater();
        if (editor is null || switchingTheater || editor.OtherSession) return;
        switchingTheater = true;
        try
        {
            UpdateTheaterCard(editor);
            if (editor.Casting) await editor.StopAsync();
            else if (!editor.CanStart) editor.ShowAndActivate();
            else
            {
                if (editor.HasOrdinaryCast)
                {
                    if (!await ConfirmSwitchAsync("切换到家庭影院？", "当前普通投放会停止。", "切换到影院")) return;
                    await viewModel.StopOrdinaryAsync();
                }
                await editor.StartConfiguredAsync();
            }
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally { switchingTheater = false; UpdateTheaterCard(editor); }
    }

    private async Task<bool> LeaveCinemaAsync()
    {
        if (cardEditor is not { Casting: true } editor || switchingTheater) return false;
        switchingTheater = true;
        try
        {
            UpdateTheaterCard(editor);
            if (!await ConfirmSwitchAsync("切换为单独投放？", "整组影院会停止，所选音响将播放普通投放音源。", "切换")) return false;
            await editor.StopAsync();
            return true;
        }
        finally { switchingTheater = false; UpdateTheaterCard(editor); }
    }

    private async Task<bool> ConfirmSwitchAsync(string title, string message, string accept)
    {
        // A speaker can also be selected from the tray while the main window
        // is hidden. Bring the dialog's XamlRoot into view before confirming.
        ShowAndActivate();
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = message,
            PrimaryButtonText = accept, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
