using Microsoft.UI.Xaml;
using MiPlay.Windows.Browser;

namespace MiPlay.Windows;

public sealed partial class MainWindow
{
    private void OnBrowserBroadcastClicked(object sender, RoutedEventArgs args) => application.ShowBrowserBroadcast();
}

public partial class App
{
    private BrowserBroadcast? browserBroadcast;
    private BrowserBroadcastWindow? browserBroadcastWindow;

    internal void ShowBrowserBroadcast()
    {
        if (platform is null || IsExiting) return;
        browserBroadcast ??= new BrowserBroadcast(platform);
        if (browserBroadcastWindow is null)
        {
            browserBroadcastWindow = new BrowserBroadcastWindow(browserBroadcast);
            browserBroadcastWindow.Closed += (_, _) => browserBroadcastWindow = null;
        }
        browserBroadcastWindow.ShowAndActivate();
    }

    private async Task DisposeBrowserBroadcastAsync()
    {
        browserBroadcastWindow?.Close();
        if (browserBroadcast is not null)
            await browserBroadcast.DisposeAsync();
    }
}
