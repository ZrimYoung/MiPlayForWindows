using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MiPlay.Windows.Appearance;
using MiPlay.Windows.ViewModels;
using global::Windows.Graphics;
using WinRT.Interop;

namespace MiPlay.Windows;

public sealed partial class SettingsWindow : Window
{
    private readonly AppWindow appWindow;
    private readonly WindowsViewModel viewModel;
    private readonly App application;
    private readonly WindowAppearance appearance;
    internal FrameworkElement RootElement => Root;

    public SettingsWindow(WindowsViewModel viewModel, App application)
    {
        this.viewModel = viewModel;
        this.application = application;
        InitializeComponent();
        Root.DataContext = viewModel;
        UnifiedOutputSettings.DataContext = application.Outputs;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        appearance = new(this, Root, AlbumBackground, application.Appearance, application.NowPlaying);
        var handle = WindowNative.GetWindowHandle(this);
        var id = Win32Interop.GetWindowIdFromWindow(handle);
        appWindow = AppWindow.GetFromWindowId(id);
        appWindow.Title = "MiPlay 设置";
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "MiPlay.ico");
        if (File.Exists(icon)) appWindow.SetIcon(icon);
        var scale = Math.Max(1, GetDpiForWindow(handle) / 96d);
        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(870 * scale), area.Width - 32);
        var height = Math.Min((int)(760 * scale), area.Height - 32);
        appWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        if (Program.ValidationReport is null)
        {
            Activated += (_, eventArgs) =>
            {
                if (eventArgs.WindowActivationState == WindowActivationState.Deactivated) return;
                RefreshMuteRecovery();
                RefreshRouteRecovery();
            };
        }
        Activated += OnAudioRouteActivated;
        InitializePreferences();
        InitializeStandardGain();
        SettingsNavigation.SelectedItem = AppearanceCategory;
    }

    public void ShowAndActivate()
    {
        appWindow.Show();
        if (appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
    }

    private async void OnAudioRouteActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            await viewModel.RefreshAudioRouteEndpointsAsync();
            await viewModel.RefreshDirectOutputDevicesAsync();
        }
    }

    private async void OnRefreshAudioRouteEndpoints(object sender, RoutedEventArgs args) =>
        await viewModel.RefreshAudioRouteEndpointsAsync();

    private void OnOpenOutputRouting(object sender, RoutedEventArgs args)
    {
        if (application.Outputs is { } outputs) outputs.Mode = Unified.UnifiedPlaybackMode.Cinema;
        application.ShowMain();
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint handle);
}
