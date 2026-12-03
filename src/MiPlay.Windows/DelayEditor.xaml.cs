using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using global::Windows.System;

namespace MiPlay.Windows;

/// <summary>Explicit edits only. The plain text editor has no wheel-to-number behavior.</summary>
public sealed partial class DelayEditor : UserControl
{
    private bool editing, updatingSlider, invalidInput;
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string),
        typeof(DelayEditor), new PropertyMetadata("播放延迟"));
    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(nameof(Compact), typeof(bool),
        typeof(DelayEditor), new PropertyMetadata(false, OnCompactChanged));
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }
    public event EventHandler? ValueChanged;
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double),
        typeof(DelayEditor), new PropertyMetadata(1000d, OnValueChanged));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public DelayEditor()
    {
        InitializeComponent();
        ApplyLayout();
        Refresh();
    }

    private static void OnCompactChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((DelayEditor)sender).ApplyLayout();

    private void ApplyLayout()
    {
        if (EditorLayout is null) return;
        var compact = Compact;
        LabelColumn.Width = new GridLength(compact ? 48 : 0);
        EditorLayout.ColumnSpacing = compact ? 8 : 0;
        EditorLayout.RowSpacing = compact ? 0 : 8;
        Grid.SetColumnSpan(DelayLabel, compact ? 1 : 2);
        Grid.SetRow(DelayControls, compact ? 0 : 1);
        Grid.SetColumn(DelayControls, compact ? 1 : 0);
        Grid.SetColumnSpan(DelayControls, compact ? 1 : 2);
        UpdateInputHint();
    }

    private void UpdateInputHint()
    {
        InputHint.Text = invalidInput ? "请输入 0–2000 的整数毫秒。" :
            "滑条每格 10 ms；输入可精确到 1 ms。回车或移出输入框应用，滚轮不改数值。";
        InputHint.Visibility = Compact && !invalidInput ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void OnValueChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var editor = (DelayEditor)sender;
        var raw = (double)args.NewValue;
        var normalized = double.IsFinite(raw) ? Math.Clamp(Math.Round(raw), 0, 2000) : (double)args.OldValue;
        if (raw != normalized) { editor.Value = normalized; return; }
        editor.Refresh();
        editor.ValueChanged?.Invoke(editor, EventArgs.Empty);
    }
    private void Refresh()
    {
        if (DelayInput is null) return;
        if (!editing) DelayInput.Text = Value.ToString("0", CultureInfo.InvariantCulture);
        updatingSlider = true;
        try { DelaySlider.Value = Math.Round(Value / 10, MidpointRounding.AwayFromZero) * 10; }
        finally { updatingSlider = false; }
        Earlier.IsEnabled = Value > 0; Later.IsEnabled = Value < 2000;
    }
    private void OnInputFocused(object sender, RoutedEventArgs args)
    {
        editing = true;
        DelayInput.SelectAll();
    }
    private void OnInputLostFocus(object sender, RoutedEventArgs args) { editing = false; CommitDraft(); }
    private void OnInputKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter) { CommitDraft(); args.Handled = true; }
        else if (args.Key == VirtualKey.Escape) { Restore(); args.Handled = true; }
    }
    internal bool CommitDraft()
    {
        if (!int.TryParse(DelayInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 0 or > 2000)
        {
            Restore(showError: true);
            return false;
        }
        Value = value;
        Restore();
        return true;
    }
    private void Restore(bool showError = false)
    {
        DelayInput.Text = Value.ToString("0", CultureInfo.InvariantCulture);
        invalidInput = showError;
        UpdateInputHint();
        Refresh();
    }
    private void OnNudge(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string text } && int.TryParse(text, out var delta))
        {
            Value = Math.Clamp(Value + delta, 0, 2000);
            Restore();
        }
    }
    private void OnSliderChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (updatingSlider || DelayInput is null) return;
        Value = Math.Clamp(Math.Round(args.NewValue / 10, MidpointRounding.AwayFromZero) * 10, 0, 2000);
        Restore();
    }
}
