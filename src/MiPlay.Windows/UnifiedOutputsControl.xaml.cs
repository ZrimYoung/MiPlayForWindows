using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MiPlay.Windows.Unified;

namespace MiPlay.Windows;

public sealed partial class UnifiedOutputsControl : UserControl
{
    public UnifiedOutputsControl() => InitializeComponent();

    private void OnOutputOptionsChanged(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Content: FontIcon icon } button) return;
        var expanded = button.IsChecked == true;
        icon.Glyph = expanded ? "\uE70E" : "\uE70D";
        if (VisualTreeHelper.GetParent(button) is Grid header &&
            VisualTreeHelper.GetParent(header) is StackPanel row &&
            row.Children.OfType<OutputRevealPanel>().FirstOrDefault() is { } details)
            details.SetExpanded(expanded, button);
    }
}

public sealed class OutputGroupTemplateSelector : DataTemplateSelector
{
    public DataTemplate LiveTemplate { get; set; } = null!;
    public DataTemplate HistoryTemplate { get; set; } = null!;

    protected override DataTemplate SelectTemplateCore(object item) =>
        item is UnifiedOutputGroup { Key: "history" } ? HistoryTemplate : LiveTemplate;

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
