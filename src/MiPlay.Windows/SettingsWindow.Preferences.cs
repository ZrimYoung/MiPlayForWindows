using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Windows.Media;

namespace MiPlay.Windows;

public sealed partial class SettingsWindow
{
    private bool updatingPreferences = true;
    private MediaPreferences MediaOptions => application.MediaPreferences;

    internal void SelectCategory(string category)
    {
        var item = SettingsNavigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == category);
        if (item is not null) SettingsNavigation.SelectedItem = item;
    }

    private void InitializePreferences()
    {
        updatingPreferences = true;
        SelectTag(ThemeChoice, application.Appearance.Theme);
        SelectTag(BackgroundChoice, application.Appearance.Background);
        ArtworkFormatChoice.ItemsSource = MediaOptions.AvailableFormats;
        ArtworkFormatChoice.SelectedItem = MediaOptions.AvailableFormats.Contains(MediaOptions.ArtworkFormat)
            ? MediaOptions.ArtworkFormat : "JPEG";
        ArtworkDimensionChoice.ItemsSource = new[] { 256, 512, 1024, 2048 };
        ArtworkDimensionChoice.SelectedItem = MediaOptions.MaxDimension;
        SelectTag(ArtworkBytesChoice, MediaOptions.MaxBytes.ToString());
        ArtworkQualityChoice.Value = MediaOptions.Quality;
        ArtworkQualityChoice.IsEnabled = MediaOptions.ArtworkFormat != "PNG";
        ArtworkPreserveToggle.IsOn = MediaOptions.PreserveOriginal;
        AppleMusicHighResolutionToggle.IsOn = MediaOptions.AppleMusicHighResolution;
        MediaEnabledToggle.IsOn = MediaOptions.Enabled;
        QqLyricsEnabledToggle.IsOn = MediaOptions.QqLyricsEnabled;
        QqStrictLocalLyricsToggle.IsOn = MediaOptions.QqStrictLocalLyrics;
        QqLyricsStatus.DataContext = QqLyricsAssociationActions.DataContext = application.NowPlaying;
        QqLyricsAssociationActions.IsEnabled = MediaOptions.Enabled && MediaOptions.QqLyricsEnabled;
        ArtworkOutputSummary.DataContext = application.NowPlaying;
        ArtworkSourceStatus.DataContext = application.NowPlaying;
        UpdateArtworkFormatHint();
        updatingPreferences = false;
    }

    private static void SelectTag(ComboBox combo, string tag) =>
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == tag);

    private void SavePreference(Action save)
    {
        if (updatingPreferences) return;
        try
        {
            save();
            SettingsSaveError.Message = MediaOptions.SaveStatus;
            SettingsSaveError.IsOpen = !string.IsNullOrEmpty(MediaOptions.SaveStatus);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SettingsSaveError.Message = $"无法保存设置。{ex.Message}";
            SettingsSaveError.IsOpen = true;
            InitializePreferences();
        }
    }

    private async void OnSettingsCategoryChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string category || AppearancePage is null) return;
        CategoryTitle.Text = item.Content?.ToString() ?? "设置";
        foreach (var page in new[] { AppearancePage, SourcePage, PlaybackPage, RoutingPage, ArtworkPage, MediaPage, DiagnosticsPage })
            page.Visibility = page.Name == category + "Page" ? Visibility.Visible : Visibility.Collapsed;
        if (category == "Source")
        {
            await viewModel.RefreshDirectOutputDevicesAsync();
            await viewModel.RefreshAudioSourcesAsync();
        }
    }
    private async void OnSettingsAudioSourcesOpened(object sender, object args) => await viewModel.RefreshAudioSourcesAsync();
    private async void OnRefreshDirectOutputs(object sender, RoutedEventArgs args) => await viewModel.RefreshDirectOutputDevicesAsync();
    private void OnThemeChoiceChanged(object sender, SelectionChangedEventArgs args) => SavePreference(() =>
    { if (ThemeChoice.SelectedItem is ComboBoxItem { Tag: string theme }) application.Appearance.Theme = theme; });
    private void OnBackgroundChoiceChanged(object sender, SelectionChangedEventArgs args) => SavePreference(() =>
    { if (BackgroundChoice.SelectedItem is ComboBoxItem { Tag: string background }) application.Appearance.Background = background; });
    private void OnArtworkFormatChanged(object sender, SelectionChangedEventArgs args) => SavePreference(() =>
    {
        if (ArtworkFormatChoice.SelectedItem is string format)
        {
            MediaOptions.ArtworkFormat = format;
            ArtworkQualityChoice.IsEnabled = format != "PNG";
            UpdateArtworkFormatHint();
        }
    });
    private void UpdateArtworkFormatHint() => ArtworkFormatHint.Text =
        MediaOptions.ArtworkFormat == "WebP" && !MediaOptions.AvailableFormats.Contains("WebP")
        ? "WebP 编码器不可用，当前使用 JPEG。"
        : MediaOptions.ArtworkFormat switch
    {
        "WebP" => "WebP 为实验格式。如果接收设备不显示封面，请改用 JPEG。",
        "PNG" => "PNG 为无损编码，大小超限时会缩小尺寸。",
        _ => "JPEG 兼容性较好。"
    };
    private void OnArtworkDimensionChanged(object sender, SelectionChangedEventArgs args) => SavePreference(() =>
    { if (ArtworkDimensionChoice.SelectedItem is int dimension) MediaOptions.MaxDimension = dimension; });
    private void OnArtworkBytesChanged(object sender, SelectionChangedEventArgs args) => SavePreference(() =>
    { if (ArtworkBytesChoice.SelectedItem is ComboBoxItem { Tag: string bytes } && int.TryParse(bytes, out var count)) MediaOptions.MaxBytes = count; });
    private void OnArtworkQualityChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => SavePreference(() =>
    { if (double.IsFinite(args.NewValue)) MediaOptions.Quality = (int)args.NewValue; });
    private void OnArtworkPreserveChanged(object sender, RoutedEventArgs args) => SavePreference(() => MediaOptions.PreserveOriginal = ArtworkPreserveToggle.IsOn);
    private void OnAppleMusicHighResolutionChanged(object sender, RoutedEventArgs args) => SavePreference(() => MediaOptions.AppleMusicHighResolution = AppleMusicHighResolutionToggle.IsOn);
    private void OnMediaEnabledChanged(object sender, RoutedEventArgs args) => SavePreference(() =>
    {
        MediaOptions.Enabled = MediaEnabledToggle.IsOn;
        QqLyricsAssociationActions.IsEnabled = MediaOptions.Enabled && MediaOptions.QqLyricsEnabled;
    });
    private void OnQqLyricsEnabledChanged(object sender, RoutedEventArgs args) => SavePreference(() =>
    {
        MediaOptions.QqLyricsEnabled = QqLyricsEnabledToggle.IsOn;
        QqLyricsAssociationActions.IsEnabled = MediaOptions.Enabled && MediaOptions.QqLyricsEnabled;
    });
    private void OnQqStrictLocalLyricsChanged(object sender, RoutedEventArgs args) => SavePreference(() => MediaOptions.QqStrictLocalLyrics = QqStrictLocalLyricsToggle.IsOn);

    private async void OnQqAssociateSong(object sender, RoutedEventArgs args)
    {
        QqLyricsAssociationActions.IsEnabled = false;
        try
        {
            QqLyricsAssociationNotice.Message = await application.ConfirmQqLyricsReferenceAsync(QqSongReference.Text);
            QqLyricsAssociationNotice.Severity = InfoBarSeverity.Success;
            QqSongReference.Text = "";
        }
        catch (Exception ex)
        {
            QqLyricsAssociationNotice.Message = ex is OperationCanceledException ? "查询已取消或超时，请重试。" : ex.Message;
            QqLyricsAssociationNotice.Severity = InfoBarSeverity.Error;
        }
        finally { QqLyricsAssociationActions.IsEnabled = MediaOptions.Enabled && MediaOptions.QqLyricsEnabled; QqLyricsAssociationNotice.IsOpen = true; }
    }

    private void OnQqForgetSong(object sender, RoutedEventArgs args)
    {
        try
        {
            QqLyricsAssociationNotice.Message = application.ForgetCurrentQqLyricsReference();
            QqLyricsAssociationNotice.Severity = InfoBarSeverity.Success;
        }
        catch (Exception ex) { QqLyricsAssociationNotice.Message = ex.Message; QqLyricsAssociationNotice.Severity = InfoBarSeverity.Error; }
        QqLyricsAssociationNotice.IsOpen = true;
    }
    private void OnResetArtwork(object sender, RoutedEventArgs args) => SavePreference(() => { MediaOptions.ResetArtwork(); InitializePreferences(); });
}
