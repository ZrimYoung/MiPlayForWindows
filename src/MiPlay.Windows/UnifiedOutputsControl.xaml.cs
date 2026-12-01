using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MiPlay.Windows.Unified;

namespace MiPlay.Windows;

public sealed partial class UnifiedOutputsControl : UserControl
{
    public UnifiedOutputsControl() => InitializeComponent();

    private void OnOutputOptionsChanged(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton { Content: FontIcon icon } button)
            icon.Glyph = button.IsChecked == true ? "\uE70E" : "\uE70D";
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
