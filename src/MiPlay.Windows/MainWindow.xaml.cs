using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using MiPlay.Windows.ViewModels;
using MiPlay.Windows.Appearance;
using global::Windows.Graphics;
using WinRT.Interop;

namespace MiPlay.Windows;

public sealed partial class MainWindow : Window
{
    private readonly App application;
    private readonly WindowsViewModel viewModel;
    private readonly AppWindow appWindow;
    private readonly WindowAppearance appearance;
    internal FrameworkElement RootElement => Root;
    internal SettingsWindow OpenSettings() => application.ShowSettings();
    internal TheaterWindow? OpenTheater() => application.ShowTheater();
    internal OutputSynchronizationWindow? OpenSynchronization() => application.ShowSynchronization();
    internal QuickControlWindow QuickControl => application.GetQuickControl();

    public MainWindow(WindowsViewModel viewModel, App application)
    {
        InitializeComponent();
        this.viewModel = viewModel; this.application = application;
        ModeSelector.SelectedItem = OrdinaryMode;
        ModeSelector.SelectionChanged += (_, _) => UpdateModePanels();
        UpdateModePanels();
        Root.DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        SystemBackdrop = new MicaBackdrop();
        MediaCard.ViewModel = application.NowPlaying;
        MediaSummary.DataContext = application.NowPlaying;
        appearance = new(this, Root, AlbumBackground, application.Appearance, application.NowPlaying);
        var handle = WindowNative.GetWindowHandle(this);
        var id = Win32Interop.GetWindowIdFromWindow(handle);
        appWindow = AppWindow.GetFromWindowId(id);
        appWindow.Title = Program.ValidationReport is null ? "MiPlay" : "MiPlay — 界面验证";
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "MiPlay.ico");
        if (File.Exists(icon)) appWindow.SetIcon(icon);
        var scale = Math.Max(1, GetDpiForWindow(handle) / 96d);
        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(720 * scale), area.Width - 32);
        var height = Math.Min((int)(840 * scale), area.Height - 32);
        appWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        appWindow.Closing += OnClosing;
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (application.IsExiting) return;
        args.Cancel = true;
        if (application.HasTray) sender.Hide();
        else _ = application.ExitAsync();
    }
    public void ShowAndActivate()
    {
        appWindow.Show();
        if (appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }
    public void ShowNotice(string message) { StartupNotice.Message = message; StartupNotice.IsOpen = true; }
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(WindowsViewModel.DiagnosticPath) || string.IsNullOrWhiteSpace(viewModel.DiagnosticPath)) return;
        StartupNotice.Severity = InfoBarSeverity.Success;
        StartupNotice.Title = "诊断已导出";
        ShowNotice(viewModel.DiagnosticPath);
    }
    private void OnErrorClosed(InfoBar sender, InfoBarClosedEventArgs args) => viewModel.ClearErrorCommand.Execute(null);
    private async void OnAudioSourcesOpened(object sender, object args) => await viewModel.RefreshAudioSourcesAsync();
    private void OnExportClicked(object sender, RoutedEventArgs args) => viewModel.ExportCommand.Execute(null);
    private void OnSettingsClicked(object sender, RoutedEventArgs args) => OpenSettings();
    private void OnTheaterClicked(object sender, RoutedEventArgs args) => OpenTheater();
    private void OnSynchronizationClicked(object sender, RoutedEventArgs args) => OpenSynchronization();
    private async void OnExitClicked(object sender, RoutedEventArgs args) => await application.ExitAsync();

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint handle);
}

public sealed class BooleanVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Visible;
}
