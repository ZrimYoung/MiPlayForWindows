using Microsoft.UI.Dispatching;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;
using MiPlay.Windows.Appearance;
using MiPlay.Windows.Media;

namespace MiPlay.Windows;

public partial class App
{
    private WindowsMediaBridge? mediaBridge;
    private AppearancePreferences? appearancePreferences;
    private NowPlayingViewModel? nowPlaying;
    private QuickControlWindow? quickControl;
    internal AppearancePreferences Appearance => appearancePreferences!;
    internal NowPlayingViewModel NowPlaying => nowPlaying!;
    internal MediaPreferences MediaPreferences => mediaBridge!.Preferences;
    internal Task<string> ConfirmQqLyricsReferenceAsync(string reference, CancellationToken token = default) =>
        mediaBridge!.ConfirmQqLyricsReferenceAsync(reference, token);
    internal string ForgetCurrentQqLyricsReference() => mediaBridge!.ForgetCurrentQqLyricsReference();
    internal string SearchQqLyricsCandidates(string commandToken) => mediaBridge!.SearchQqLyricsCandidates(commandToken);
    internal Task<string> SelectQqLyricsCandidateAsync(QqLyricsCandidateItem candidate, bool remember) =>
        mediaBridge!.SelectQqLyricsCandidateAsync(candidate.SongId, candidate.CommandToken, remember);

    private void InitializePresentation(DesktopController controller)
    {
        appearancePreferences = new AppearancePreferences(store!.DirectoryPath);
        mediaBridge = new WindowsMediaBridge(controller, DispatcherQueue.GetForCurrentThread(), store.DirectoryPath);
        nowPlaying = Program.ValidationReport is null ? mediaBridge.ViewModel : NowPlayingViewModel.CreatePreview();
        if (Program.ValidationReport is null) _ = StartMediaAsync();
    }
    private async Task StartMediaAsync()
    {
        try { await mediaBridge!.StartAsync(); }
        catch (Exception ex) { store?.Log("media-startup", ex.Message); }
    }
    internal void ShowMain() => window?.ShowAndActivate();
    private void ShowQuickControl(int x, int y)
    {
        if (IsExiting || viewModel is null) return;
        GetQuickControl().ShowAt(x, y);
    }
    internal QuickControlWindow GetQuickControl() => quickControl ??= new(this, viewModel!, NowPlaying, Appearance);
}
