using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using global::Windows.UI.ViewManagement;

namespace MiPlay.Windows;

/// <summary>Reveals a device's controls while animating the space they occupy in the list.</summary>
public sealed class OutputRevealPanel : Panel
{
    private const double DurationMilliseconds = 180;
    private readonly RectangleGeometry revealClip = new();
    private DispatcherQueueTimer? timer;
    private bool expanded;
    private double progress;
    private double startProgress;
    private long animationStart;

    public OutputRevealPanel()
    {
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        GettingFocus += (_, args) => { if (!expanded) args.TryCancel(); };
        Unloaded += (_, _) => Complete();
    }

    internal bool IsAnimating => timer?.IsRunning == true;

    internal void SetExpanded(bool value, ToggleButton toggle)
    {
        if (expanded == value) return;
        if (!value) ReturnFocus(toggle);
        expanded = value;
        IsHitTestVisible = value;
        if (value) Visibility = Visibility.Visible;

        var target = value ? 1d : 0d;
        if (!toggle.IsLoaded || !new UISettings().AnimationsEnabled || progress == target)
        {
            Complete();
            return;
        }

        // Start reversals from the displayed height rather than either endpoint.
        startProgress = progress;
        animationStart = Stopwatch.GetTimestamp();
        if (timer is null)
        {
            timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(1000d / 60);
            timer.Tick += OnTick;
        }
        timer.Start();
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        var t = Stopwatch.GetElapsedTime(animationStart).TotalMilliseconds / DurationMilliseconds;
        if (t >= 1)
        {
            Complete();
            return;
        }

        var remaining = 1 - t;
        var eased = 1 - remaining * remaining * remaining;
        progress = startProgress + ((expanded ? 1 : 0) - startProgress) * eased;
        InvalidateMeasure();
    }

    private void Complete()
    {
        timer?.Stop();
        progress = expanded ? 1 : 0;
        Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Clip = null;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;
        var details = Children[0];
        details.Measure(new(availableSize.Width, double.PositiveInfinity));
        return new(details.DesiredSize.Width, details.DesiredSize.Height * progress);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count > 0)
        {
            var details = Children[0];
            details.Arrange(new(0, 0, finalSize.Width, details.DesiredSize.Height));
        }
        if (progress < 1)
        {
            revealClip.Rect = new(0, 0, finalSize.Width, finalSize.Height);
            Clip = revealClip;
        }
        return finalSize;
    }

    private void ReturnFocus(ToggleButton toggle)
    {
        if (XamlRoot is not { } root) return;
        for (var element = FocusManager.GetFocusedElement(root) as DependencyObject;
             element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (!ReferenceEquals(element, this)) continue;
            toggle.Focus(FocusState.Programmatic);
            break;
        }
    }
}
