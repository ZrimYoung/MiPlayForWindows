using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;
using global::Windows.UI.ViewManagement;
using MiPlay.Windows.Media;

namespace MiPlay.Windows.Appearance;

/// <summary>Per-window presentation; never changes capture or playback settings.</summary>
internal sealed class WindowAppearance : IDisposable
{
    private readonly Window window;
    private readonly FrameworkElement root;
    private readonly Image? album;
    private readonly AppearancePreferences preferences;
    private readonly NowPlayingViewModel media;
    private readonly UISettings ui = new();
    private bool effectsSubscribed, colorsSubscribed;
    private long revision;
    private bool disposed;
    private byte[]? shownBytes;

    internal WindowAppearance(Window window, FrameworkElement root, Image? album,
        AppearancePreferences preferences, NowPlayingViewModel media)
    {
        this.window = window; this.root = root; this.album = album;
        this.preferences = preferences; this.media = media;
        preferences.PropertyChanged += OnPreferencesChanged;
        media.PropertyChanged += OnMediaChanged;
        root.ActualThemeChanged += OnThemeChanged;
        // AccessibilitySettings.HighContrastChanged can return E_ELEMENTNOTFOUND
        // in an unpackaged desktop host. Use the desktop setting and UI colors.
        try { ui.AdvancedEffectsEnabledChanged += OnEffectsChanged; effectsSubscribed = true; } catch (COMException) { }
        try { ui.ColorValuesChanged += OnColorsChanged; colorsSubscribed = true; } catch (COMException) { }
        window.Closed += OnClosed;
        Apply();
    }

    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs args) => Apply();
    private void OnMediaChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(NowPlayingViewModel.ArtworkBytes)) _ = UpdateArtworkAsync();
    }
    private void OnThemeChanged(FrameworkElement sender, object args) => Apply();
    private void OnEffectsChanged(UISettings sender, object args) => root.DispatcherQueue.TryEnqueue(Apply);
    private void OnColorsChanged(UISettings sender, object args) => root.DispatcherQueue.TryEnqueue(Apply);
    private void OnClosed(object sender, WindowEventArgs args) => Dispose();

    private void Apply()
    {
        if (disposed) return;
        var theme = preferences.Theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        if (root.RequestedTheme != theme) root.RequestedTheme = theme;
        var highContrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        var contrasting = SystemParametersInfo(0x0042, highContrast.Size, ref highContrast, 0) && (highContrast.Flags & 1) != 0;
        bool effects; try { effects = ui.AdvancedEffectsEnabled; } catch (COMException) { effects = false; }
        var showAlbum = preferences.Background == "Album" && effects && !contrasting;
        var useMica = !showAlbum && effects && !contrasting;
        if (useMica && window.SystemBackdrop is not MicaBackdrop) window.SystemBackdrop = new MicaBackdrop();
        else if (!useMica && window.SystemBackdrop is not null) window.SystemBackdrop = null;
        if (root.FindName("OpaqueBackground") is FrameworkElement fill)
            fill.Visibility = useMica ? Visibility.Collapsed : Visibility.Visible;
        if (album is not null)
        {
            album.Visibility = showAlbum ? Visibility.Visible : Visibility.Collapsed;
            album.Opacity = root.ActualTheme == ElementTheme.Light ? .14 : .25;
            if (showAlbum) _ = UpdateArtworkAsync();
        }
    }

    private async Task UpdateArtworkAsync()
    {
        if (disposed || album is null || album.Visibility != Visibility.Visible) return;
        var bytes = media.ArtworkBytes;
        if (ReferenceEquals(bytes, shownBytes)) return;
        shownBytes = bytes;
        var version = ++revision;
        if (bytes is null || bytes.Length == 0) { album.Source = null; return; }
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer()); stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            const int size = 48;
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = size, ScaledHeight = size }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            var pixels = data.DetachPixelData();
            // Tiny, prepared image: blur once per cover off the UI thread.
            pixels = await Task.Run(() => Blur(pixels, size));
            var bitmap = new WriteableBitmap(size, size);
            using (var output = bitmap.PixelBuffer.AsStream()) output.Write(pixels);
            if (!disposed && version == revision) album.Source = bitmap;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException or IOException)
        {
            if (!disposed && version == revision) album.Source = null;
        }
    }

    private static byte[] Blur(byte[] pixels, int size)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            var next = new byte[pixels.Length];
            for (var y = 0; y < size; y++) for (var x = 0; x < size; x++) for (var c = 0; c < 4; c++)
            {
                var total = 0; var count = 0;
                for (var dy = -3; dy <= 3; dy++) for (var dx = -3; dx <= 3; dx++)
                {
                    var xx = Math.Clamp(x + dx, 0, size - 1); var yy = Math.Clamp(y + dy, 0, size - 1);
                    total += pixels[(yy * size + xx) * 4 + c]; count++;
                }
                next[(y * size + x) * 4 + c] = (byte)(total / count);
            }
            pixels = next;
        }
        return pixels;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; revision++;
        preferences.PropertyChanged -= OnPreferencesChanged;
        media.PropertyChanged -= OnMediaChanged;
        root.ActualThemeChanged -= OnThemeChanged;
        if (effectsSubscribed) ui.AdvancedEffectsEnabledChanged -= OnEffectsChanged;
        if (colorsSubscribed) ui.ColorValuesChanged -= OnColorsChanged;
        window.Closed -= OnClosed;
    }
    [StructLayout(LayoutKind.Sequential)] private struct HighContrast { public uint Size, Flags; public nint DefaultScheme; }
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, ref HighContrast value, uint update);
}
