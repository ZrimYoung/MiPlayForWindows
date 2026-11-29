using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MiPlay.Windows;

public sealed partial class MainWindow
{
    private bool switchingTheater;
    private TheaterWindow? theaterEditor;

    private void UpdateModePanels()
    {
        var cinema = ModeSelector.SelectedItem == CinemaMode;
        OrdinarySourcePane.Visibility = OrdinaryHeading.Visibility = OrdinaryOutputs.Visibility =
            cinema ? Visibility.Collapsed : Visibility.Visible;
        CinemaPane.Visibility = cinema ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlaybackStatus();
    }

    private void UpdatePlaybackStatus()
    {
        var idleCinema = ModeSelector.SelectedItem == CinemaMode &&
            theaterEditor is not { Casting: true } && theaterEditor is not { HasOrdinaryCast: true };
        PlaybackStatus.Visibility = idleCinema ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void UpdateTheaterMode(TheaterWindow editor)
    {
        theaterEditor = editor;
        if (editor.Casting && !viewModel.CinemaPlaying) ModeSelector.SelectedItem = CinemaMode;
        if (!ReferenceEquals(TheaterOutputs.ItemsSource, editor.RoomOutputs)) TheaterOutputs.ItemsSource = editor.RoomOutputs;
        EmptyLayout.Visibility = editor.HasOutputs ? Visibility.Collapsed : Visibility.Visible;
        TheaterSource.Text = editor.SourceSummary;
        TheaterNotice.Text = editor.DashboardNotice;
        TheaterNotice.Visibility = TheaterNotice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        TheaterToggle.Content = editor.Casting ? "停止影院" : editor.OtherSession ? "试听或同步中" :
            !editor.CanStart ? (editor.HasOutputs ? "检查布局" : "布置影院") : editor.HasOrdinaryCast ? "切换为影院投放" :
            editor.HasDraft ? "应用并投放" : "开始投放";
        TheaterToggle.IsEnabled = !switchingTheater && !editor.OtherSession;
        TheaterEdit.Visibility = editor.CanStart || editor.Casting || editor.OtherSession ? Visibility.Visible : Visibility.Collapsed;
        viewModel.UpdateCinemaState(editor.Casting, editor.PlayingDevices);
        UpdatePlaybackStatus();
    }

    private async void OnTheaterToggle(object sender, RoutedEventArgs args)
    {
        var editor = application.PrepareTheater();
        if (editor is null || switchingTheater || editor.OtherSession) return;
        switchingTheater = true;
        try
        {
            UpdateTheaterMode(editor);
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
        finally { switchingTheater = false; UpdateTheaterMode(editor); }
    }

    private async Task<bool> LeaveCinemaAsync()
    {
        if (theaterEditor is not { Casting: true } editor || switchingTheater) return false;
        switchingTheater = true;
        try
        {
            UpdateTheaterMode(editor);
            if (!await ConfirmSwitchAsync("切换为单独投放？", "整组影院会停止，所选音响将播放普通投放音源。", "切换")) return false;
            await editor.StopAsync();
            ModeSelector.SelectedItem = OrdinaryMode;
            return true;
        }
        finally { switchingTheater = false; UpdateTheaterMode(editor); }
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
