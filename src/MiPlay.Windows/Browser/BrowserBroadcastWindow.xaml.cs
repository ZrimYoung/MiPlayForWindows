using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Graphics;
using global::Windows.Storage.Streams;
using WinRT.Interop;

namespace MiPlay.Windows.Browser;

public sealed partial class BrowserBroadcastWindow : Window
{
    private readonly BrowserBroadcast broadcast;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Uri? shownUrl;
    private bool busy;

    internal BrowserBroadcastWindow(BrowserBroadcast broadcast)
    {
        this.broadcast = broadcast;
        InitializeComponent();
        Title = "MiPlay — 网页接收";
        SystemBackdrop = new MicaBackdrop();
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "MiPlay.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        var handle = WindowNative.GetWindowHandle(this);
        var area = DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(handle), DisplayAreaFallback.Primary).WorkArea;
        var scale = Math.Max(1, GetDpiForWindow(handle) / 96d);
        var width = Math.Min((int)(500 * scale), area.Width - 32);
        var height = Math.Min((int)(610 * scale), area.Height - 32);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        Closed += (_, _) => timer.Stop();
        timer.Tick += async (_, _) => await UpdateAsync();
        LoadNetworks();
        timer.Start();
    }

    internal void ShowAndActivate()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        _ = UpdateAsync();
    }

    private void LoadNetworks()
    {
        var selectedAddress = (NetworkPicker.SelectedItem as BrowserNetwork)?.Address;
        var networks = BrowserNetwork.Find();
        NetworkPicker.ItemsSource = networks;
        NetworkPicker.SelectedItem = networks.FirstOrDefault(network => network.Address.Equals(selectedAddress)) ?? networks.FirstOrDefault();
        UpdateButtons();
    }

    private void OnNetworkChanged(object sender, SelectionChangedEventArgs args) => UpdateButtons();
    private void OnReloadClicked(object sender, RoutedEventArgs args) { LoadNetworks(); _ = UpdateAsync(); }

    private async void OnStartClicked(object sender, RoutedEventArgs args)
    {
        if (NetworkPicker.SelectedItem is BrowserNetwork network) await RunAsync(() => broadcast.StartAsync(network));
    }

    private async void OnStopClicked(object sender, RoutedEventArgs args) => await RunAsync(broadcast.StopAsync);

    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        ErrorBar.IsOpen = false;
        UpdateButtons();
        try { await action(); }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { busy = false; await UpdateAsync(); }
    }

    private async Task UpdateAsync()
    {
        var url = broadcast.JoinUrl;
        if (url is null)
        {
            StatusText.Text = NetworkPicker.Items.Count == 0 ? "未找到可用的私有 IPv4 局域网，请连接网络后刷新。" : "分享已停止";
            LinkText.Text = "";
            SharePanel.Visibility = Visibility.Collapsed;
            JoinCode.Source = null;
            shownUrl = null;
            if (broadcast.Failure is { } failure && ErrorBar.Message != failure) ShowError(failure);
        }
        else
        {
            var stats = broadcast.Stats;
            StatusText.Text = $"{stats.ListenerCount} 台正在收听 · 采集缓冲 {stats.BufferedMilliseconds} ms · 当前收听端丢弃包 {stats.DroppedPackets}";
            if (shownUrl != url)
            {
                shownUrl = url;
                LinkText.Text = url.AbsoluteUri;
                SharePanel.Visibility = Visibility.Visible;
                try { await SetJoinCodeAsync(url); }
                catch (Exception ex) { ShowError(ex.Message); }
            }
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var running = broadcast.JoinUrl is not null;
        StartButton.IsEnabled = !busy && !running && NetworkPicker.SelectedItem is BrowserNetwork;
        StopButton.IsEnabled = !busy && running;
        ReloadButton.IsEnabled = NetworkPicker.IsEnabled = !busy && !running;
    }

    private async Task SetJoinCodeAsync(Uri url)
    {
        using var creator = new QRCodeGenerator();
        using var data = creator.CreateQrCode(url.AbsoluteUri, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(png.GetGraphic(5));
        await writer.StoreAsync();
        writer.DetachStream();
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        if (shownUrl == url) JoinCode.Source = bitmap;
    }

    private void OnCopyClicked(object sender, RoutedEventArgs args)
    {
        if (broadcast.JoinUrl is not { } url) return;
        var data = new DataPackage();
        data.SetText(url.AbsoluteUri);
        Clipboard.SetContent(data);
    }

    private void ShowError(string message)
    {
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);
}
