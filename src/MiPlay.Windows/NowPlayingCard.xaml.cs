using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using MiPlay.Windows.Media;

namespace MiPlay.Windows;

public sealed partial class NowPlayingCard : UserControl
{
    private NowPlayingViewModel? subscribed;
    private readonly DispatcherQueueTimer seekTimer;
    private bool updating, dragging, pendingSeek;
    private string identity = "";
    public NowPlayingViewModel? ViewModel { get => DataContext as NowPlayingViewModel; set => DataContext = value; }

    public NowPlayingCard()
    {
        InitializeComponent();
        seekTimer = DispatcherQueue.CreateTimer(); seekTimer.Interval = TimeSpan.FromMilliseconds(400); seekTimer.IsRepeating = false;
        seekTimer.Tick += (_, _) => CommitSeek();
        ProgressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => dragging = true), true);
        ProgressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => { dragging = false; CommitSeek(); }), true);
        ProgressSlider.PointerCaptureLost += (_, _) => { dragging = false; CommitSeek(); };
        Loaded += (_, _) => Subscribe();
        Unloaded += (_, _) => { seekTimer.Stop(); pendingSeek = false; Unsubscribe(); };
        DataContextChanged += (_, _) => { if (IsLoaded) Subscribe(); };
    }
    private void Subscribe()
    {
        Unsubscribe(); subscribed = ViewModel;
        if (subscribed is not null) subscribed.PropertyChanged += OnModelChanged;
        RefreshProgress();
    }
    private void Unsubscribe() { if (subscribed is not null) subscribed.PropertyChanged -= OnModelChanged; subscribed = null; }
    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(NowPlayingViewModel.PositionSeconds) or nameof(NowPlayingViewModel.DurationSeconds)
            or nameof(NowPlayingViewModel.TrackIdentity) or nameof(NowPlayingViewModel.CanSeek) or null) RefreshProgress();
    }
    private void RefreshProgress()
    {
        var model = ViewModel;
        if (identity != model?.TrackIdentity)
        { identity = model?.TrackIdentity ?? ""; seekTimer.Stop(); pendingSeek = dragging = false; }
        updating = true;
        try
        {
            ProgressSlider.IsEnabled = model?.CanSeek == true;
            ProgressSlider.Maximum = model?.DurationSeconds ?? 1;
            if (!dragging && !pendingSeek) ProgressSlider.Value = Math.Clamp(model?.PositionSeconds ?? 0, 0, ProgressSlider.Maximum);
        }
        finally { updating = false; }
    }
    private void OnProgressChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (updating || ViewModel?.CanSeek != true) return;
        pendingSeek = true;
        if (!dragging) { seekTimer.Stop(); seekTimer.Start(); }
    }
    private void CommitSeek()
    {
        if (dragging || !pendingSeek) return;
        pendingSeek = false; seekTimer.Stop();
        if (ViewModel is { CanSeek: true } model && model.TrackIdentity == identity) _ = model.SeekAsync(ProgressSlider.Value);
    }
}
