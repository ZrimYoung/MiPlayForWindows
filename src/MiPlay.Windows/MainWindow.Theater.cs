using System.ComponentModel;
using Microsoft.UI.Xaml;
using MiPlay.Windows.Unified;

namespace MiPlay.Windows;

public sealed partial class MainWindow
{
    internal UnifiedOutputsViewModel? Outputs { get; private set; }
    private bool updatingMode;

    internal void BindOutputs(UnifiedOutputsViewModel outputs)
    {
        Outputs = outputs;
        PlaybackStatus.DataContext = outputs;
        OutputsHeading.DataContext = UnifiedOutputs.DataContext = outputs;
        outputs.PropertyChanged += OnOutputsChanged;
        Closed += (_, _) => outputs.PropertyChanged -= OnOutputsChanged;
        UpdateModeFromState();
    }

    private void OnOutputsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(UnifiedOutputsViewModel.Mode)) UpdateModeFromState();
    }

    private void UpdateModeFromState()
    {
        updatingMode = true;
        try
        {
            ModeSelector.SelectedItem = Outputs?.Mode == UnifiedPlaybackMode.Cinema ? CinemaMode : OrdinaryMode;
            UpdateModePanels();
        }
        finally { updatingMode = false; }
    }

    private void UpdateModePanels()
    {
        var cinema = ModeSelector.SelectedItem == CinemaMode;
        TheaterEdit.Visibility = cinema ? Visibility.Visible : Visibility.Collapsed;
        ModeHint.Text = cinema
            ? "影院模式按设备保存声道。未配置的设备播放立体声，多声道输入会下混。"
            : "普通模式播放立体声。选择设备后，点开始投放。";
        if (!updatingMode && Outputs is not null)
            Outputs.Mode = cinema ? UnifiedPlaybackMode.Cinema : UnifiedPlaybackMode.Standard;
    }

    internal void UpdateTheaterMode(TheaterWindow editor)
    {
        viewModel.UpdateCinemaState(editor.Casting, editor.PlayingDevices);
    }
}
