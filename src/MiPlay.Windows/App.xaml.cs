using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;
using MiPlay.Windows.ViewModels;
using MiPlay.Windows.Unified;
using WinRT.Interop;

namespace MiPlay.Windows;

public partial class App : Application
{
    private IDesktopAudioPlatform? platform;
    private DesktopStore? store;
    private DesktopController? desktopController;
    private WindowsViewModel? viewModel;
    private MainWindow? window;
    private SettingsWindow? settingsWindow;
    private TheaterWindow? theaterWindow;
    private OutputSynchronizationWindow? synchronizationWindow;
    private TrayIconService? tray;
    private TrayMenuWindow? trayMenu;
    private Task? exitTask;
    internal UnifiedOutputsViewModel? Outputs { get; private set; }
    internal bool IsExiting { get; private set; }
    internal bool HasTray => tray is not null;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => store?.Log("unhandled", e.Exception.ToString());
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            DesktopController controller;
            if (Program.ValidationReport is not null)
            {
                controller = Validation.WindowsUiValidation.CreateController(out platform, out store);
            }
            else
            {
                store = new DesktopStore(Environment.GetEnvironmentVariable("MIPLAY_PROFILE_DIRECTORY"));
                platform = new WindowsAudioPlatform();
                controller = new DesktopController(platform, new SpeakerDiscovery(), store);
            }
            desktopController = controller;
            StandardGain = StandardGainPreferences.Load(store.DirectoryPath);
            viewModel = new WindowsViewModel(controller, DispatcherQueue.GetForCurrentThread());
            InitializePresentation(controller);
            viewModel.StopTheater = async () =>
            {
                if (synchronizationWindow is not null) await synchronizationWindow.StopAsync();
                if (theaterWindow is not null) await theaterWindow.StopAsync();
            };
            window = new MainWindow(viewModel, this);
            // Use the same native tray and closing path in explicit UI validation.
            {
                try
                {
                    trayMenu = new TrayMenuWindow(window.ShowAndActivate, viewModel.StopAsync, ExitAsync, () => ShowSettings());
                    tray = new TrayIconService(WindowNative.GetWindowHandle(window),
                        ShowQuickControl, (x, y) => trayMenu.ShowAt(x, y));
                }
                catch (Exception e)
                {
                    store.Log("tray", e.Message);
                    trayMenu?.Close(); trayMenu = null;
                    window.ShowNotice("通知区图标不可用，关闭窗口时将退出应用。");
                }
            }
            window.Activate();
            PrepareTheater();
            store.Log("startup", "WinUI 3 window activated");
            if (Program.ValidationReport is { } report)
                _ = Validation.WindowsUiValidation.RunAsync(window, viewModel, controller, report, ExitAsync);
            else viewModel.StartDiscovery();
        }
        catch (Exception e)
        {
            store?.Log("startup", e.ToString());
            var error = new Window { Title = "MiPlay — 启动失败" };
            error.Content = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = $"无法启动 MiPlay。\n{e.Message}", Margin = new Thickness(24),
                TextWrapping = TextWrapping.Wrap
            };
            error.Closed += (_, _) => { platform?.Dispose(); Exit(); };
            error.Activate();
        }
    }

    internal Task ExitAsync() => exitTask ??= ExitCoreAsync();

    internal TheaterWindow? PrepareTheater()
    {
        if (IsExiting || platform is null || desktopController is null || store is null) return null;
        try
        {
            if (theaterWindow is null)
            {
                theaterWindow = new TheaterWindow(desktopController, store.DirectoryPath, platform);
                theaterWindow.SetStandardGain(StandardGain.EffectiveDecibels);
                theaterWindow.BindLoudnessMedia(NowPlaying);
                theaterWindow.OpenSynchronization = () => ShowSynchronization();
                theaterWindow.UnifiedDialogRoot = () => window?.RootElement.XamlRoot;
                theaterWindow.ShowUnifiedOwner = () => window?.ShowAndActivate();
                theaterWindow.DashboardChanged += () => window?.UpdateTheaterMode(theaterWindow);
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                Outputs = new UnifiedOutputsViewModel(theaterWindow, store.DirectoryPath,
                    action => { if (dispatcher.HasThreadAccess) action(); else dispatcher.TryEnqueue(() => action()); });
                window?.BindOutputs(Outputs);
                window?.UpdateTheaterMode(theaterWindow);
            }
            return theaterWindow;
        }
        catch (Exception e) { window?.ShowNotice($"无法打开家庭影院。{e.Message}"); }
        return null;
    }

    internal TheaterWindow? ShowTheater()
    {
        var editor = PrepareTheater();
        editor?.ShowAndActivate();
        return editor;
    }

    internal SettingsWindow ShowSettings()
    {
        if (settingsWindow is null)
        {
            settingsWindow = new SettingsWindow(viewModel!, this);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
        }
        settingsWindow.ShowAndActivate();
        return settingsWindow;
    }

    internal OutputSynchronizationWindow? ShowSynchronization()
    {
        if (IsExiting || desktopController is null) return null;
        if (synchronizationWindow is null)
        {
            synchronizationWindow = new(desktopController);
            synchronizationWindow.Closed += (_, _) => synchronizationWindow = null;
        }
        synchronizationWindow.AppWindow.Show();
        if (synchronizationWindow.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.Restore();
        synchronizationWindow.Activate();
        return synchronizationWindow;
    }

    private async Task ExitCoreAsync()
    {
        IsExiting = true;
        try
        {
            try { if (synchronizationWindow is not null) await synchronizationWindow.CloseAsync(); }
            catch (Exception e) { store?.Log("synchronization-shutdown", e.Message); }
            try { await DisposeBrowserBroadcastAsync(); }
            catch (Exception e) { store?.Log("browser-shutdown", e.Message); }
            if (Outputs is { } outputs)
            {
                outputs.Dispose();
                await outputs.WaitForIdleAsync();
            }
            try { if (theaterWindow is not null) await theaterWindow.CloseAsync(); }
            catch (Exception e) { store?.Log("theater-shutdown", e.Message); }
            try { if (mediaBridge is not null) await mediaBridge.DisposeAsync(); }
            catch (Exception e) { store?.Log("media-shutdown", e.Message); }
            if (viewModel is not null) await viewModel.DisposeAsync();
        }
        catch (Exception e) { store?.Log("shutdown", e.Message); }
        finally
        {
            platform?.Dispose();
            tray?.Dispose();
            trayMenu?.Close();
            quickControl?.Close();
            settingsWindow?.Close();
            window?.Close();
            Exit();
        }
    }
}
