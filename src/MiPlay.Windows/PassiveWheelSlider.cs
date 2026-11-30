using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MiPlay.Windows;

/// <summary>Keep the native slider and keyboard behavior; wheel input belongs to the page.</summary>
public sealed class PassiveWheelSlider : Slider
{
    public PassiveWheelSlider() => DefaultStyleKey = typeof(Slider);
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs args)
    {
        // Do not invoke Slider's numeric stepping. Leave the event unhandled
        // so an enclosing ScrollViewer can scroll as usual.
    }
}
