using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using MiPlay.Windows.Appearance;
using MiPlay.Windows.Media;
using MiPlay.Windows.ViewModels;
using global::Windows.Graphics;
using global::Windows.System;
using WinRT.Interop;

namespace MiPlay.Windows;

public sealed partial class QuickControlWindow : Window
{
    private readonly App application;
    private readonly nint handle;
    private readonly WindowAppearance appearance;
    internal FrameworkElement RootElement => Root;

    internal QuickControlWindow(App application, WindowsViewModel viewModel,
        NowPlayingViewModel media, AppearancePreferences preferences)
    {
        this.application = application;
        InitializeComponent();
        Root.DataContext = application.Outputs;
        MediaCard.ViewModel = media;
        Title = "MiPlay 快捷控制";
        handle = WindowNative.GetWindowHandle(this);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false; presenter.IsMaximizable = false; presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        appearance = new(this, Root, AlbumBackground, preferences, media);
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) AppWindow.Hide(); };
        Root.KeyDown += (_, args) => { if (args.Key == VirtualKey.Escape) { AppWindow.Hide(); args.Handled = true; } };
        AppWindow.Closing += (_, args) => { if (!application.IsExiting) { args.Cancel = true; AppWindow.Hide(); } };
    }

    internal void ShowAt(int x, int y)
    {
        if (AppWindow.IsVisible) { AppWindow.Hide(); return; }
        var area = DisplayArea.GetFromPoint(new PointInt32(x, y), DisplayAreaFallback.Nearest).WorkArea;
        var scale = Math.Max(1, GetDpiForWindow(handle) / 96d);
        var width = Math.Min((int)(420 * scale), area.Width - 24);
        var height = Math.Min((int)(680 * scale), area.Height - 24);
        var left = Math.Clamp(x - width, area.X + 12, area.X + area.Width - width - 12);
        var top = Math.Clamp(y - height - 12, area.Y + 12, area.Y + area.Height - height - 12);
        AppWindow.MoveAndResize(new RectInt32(left, top, width, height));
        AppWindow.Show(); Activate();
    }
    private void OnOpen(object sender, RoutedEventArgs args) { AppWindow.Hide(); application.ShowMain(); }
    private void OnSettings(object sender, RoutedEventArgs args) { AppWindow.Hide(); application.ShowSettings(); }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint handle);
}
