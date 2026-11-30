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
    private bool editing, updatingSlider;
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string),
        typeof(DelayEditor), new PropertyMetadata("播放延迟"));
    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public event EventHandler? ValueChanged;
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double),
        typeof(DelayEditor), new PropertyMetadata(1000d, OnValueChanged));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public DelayEditor() { InitializeComponent(); Refresh(); }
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
            Restore(); InputHint.Text = "请输入 0–2000 的整数毫秒。";
            return false;
        }
        Value = value;
        Restore();
        return true;
    }
    private void Restore()
    {
        DelayInput.Text = Value.ToString("0", CultureInfo.InvariantCulture);
        InputHint.Text = "滑条每格 10 ms；输入可精确到 1 ms。回车或移出输入框应用，滚轮不改数值。";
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
