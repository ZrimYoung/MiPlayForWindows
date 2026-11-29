using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace MiPlay.Windows;

internal sealed record TheaterDelayTarget(
    string Id, string Name, int DelayMilliseconds, bool Available, Action<int> ApplyDelay);

internal sealed class TheaterDelayCalibrationDialog
{
    private const int MaximumDelayMilliseconds = 2000;
    private const int StepMilliseconds = 10;

    private readonly Func<Task> startBeats;
    private readonly Func<Task> stopBeats;
    private readonly Dictionary<string, TargetControl> targets = new(StringComparer.Ordinal);
    private readonly InfoBar error = new() { Severity = InfoBarSeverity.Error, IsClosable = true };
    private readonly ContentDialog dialog;
    private Task? stopTask;
    private bool shown;
    private bool running;
    private bool ownsRun;
    private bool transitioning;
    private bool closing;

    internal Button BeatButton { get; } = new() { Name = "CalibrationBeatButton" };
    internal StackPanel DeviceRows { get; } = new() { Name = "CalibrationDeviceRows", Spacing = 12 };
    internal FrameworkElement Content => (FrameworkElement)dialog.Content;

    internal TheaterDelayCalibrationDialog(XamlRoot xamlRoot, IReadOnlyList<TheaterDelayTarget> outputs,
        Func<Task> startBeats, Func<Task> stopBeats)
    {
        this.startBeats = startBeats;
        this.stopBeats = stopBeats;

        foreach (var output in outputs)
        {
            var target = new TargetControl(output, ShowError);
            targets.Add(output.Id, target);
            DeviceRows.Children.Add(target.Row);
        }
        if (outputs.Count == 0) DeviceRows.Children.Add(new TextBlock { Text = "请先在家庭影院添加音响。" });

        error.Name = "CalibrationError";
        var guidance = new TextBlock
        {
            Text = "在听音位置播放低音量节拍。给先响的音响增加延迟，直到节拍听起来重合。",
            TextWrapping = TextWrapping.Wrap
        };
        var devices = new ScrollViewer
        {
            Content = DeviceRows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 320
        };
        dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "手动延迟校准",
            CloseButtonText = "完成",
            Content = new StackPanel { Spacing = 14, Children = { guidance, BeatButton, devices, error } }
        };
        BeatButton.Click += OnBeatClick;
        dialog.Closing += OnClosing;
        UpdateBeatButton();
    }

    internal async Task ShowAsync()
    {
        if (shown) throw new InvalidOperationException("这个校准窗口已经打开过。");
        shown = true;
        await dialog.ShowAsync();
    }

    internal void Close() => dialog.Hide();

    internal void UpdateTarget(string id, bool available, string? status = null)
    {
        if (!targets.TryGetValue(id, out var target)) return;
        target.Update(available, status);
        UpdateBeatButton();
    }

    internal void SetRunning(bool isRunning)
    {
        running = isRunning;
        if (!isRunning && !transitioning) ownsRun = false;
        UpdateBeatButton();
    }

    private async void OnBeatClick(object sender, RoutedEventArgs args)
    {
        if (closing || transitioning) return;
        var stopping = running || ownsRun;
        transitioning = true;
        error.IsOpen = false;
        UpdateBeatButton();
        try
        {
            if (stopping) await StopOwnedRunAsync();
            else
            {
                ownsRun = true;
                stopTask = null;
                await startBeats();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closing) ShowError(ex.Message); }
        finally
        {
            transitioning = false;
            if (!running) ownsRun = false;
            UpdateBeatButton();
        }
    }

    private async void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (closing) { args.Cancel = true; return; }
        closing = true;
        UpdateBeatButton();
        var deferral = args.GetDeferral();
        try { await StopOwnedRunAsync(); }
        catch (Exception ex)
        {
            args.Cancel = true;
            closing = false;
            ShowError(ex.Message);
            UpdateBeatButton();
        }
        finally { deferral.Complete(); }
    }

    private async Task StopOwnedRunAsync()
    {
        if (!ownsRun && !running) return;
        try
        {
            await (stopTask ??= stopBeats());
            ownsRun = false;
            running = false;
        }
        catch
        {
            stopTask = null;
            throw;
        }
    }

    private void UpdateBeatButton()
    {
        BeatButton.Content = running ? "停止校准节拍" : transitioning ? "正在准备校准节拍…" : "播放校准节拍";
        BeatButton.IsEnabled = !closing && !transitioning && (running || targets.Values.Any(target => target.Available));
    }

    private void ShowError(string message)
    {
        error.Message = message;
        error.IsOpen = true;
    }

    private sealed class TargetControl
    {
        private readonly NumberBox delay;
        private readonly Button decrease;
        private readonly Button increase;
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
        private int appliedDelay;

        internal StackPanel Row { get; }
        internal bool Available { get; private set; }

        internal TargetControl(TheaterDelayTarget target, Action<string> showError)
        {
            appliedDelay = Math.Clamp(target.DelayMilliseconds, 0, MaximumDelayMilliseconds);
            delay = new NumberBox
            {
                Minimum = 0, Maximum = MaximumDelayMilliseconds, Value = appliedDelay,
                SmallChange = 1, LargeChange = StepMilliseconds, MinWidth = 100
            };
            decrease = new Button { Content = "−10" };
            increase = new Button { Content = "+10" };
            AutomationProperties.SetName(delay, $"{target.Name}延迟，毫秒");
            AutomationProperties.SetName(decrease, $"{target.Name}减少十毫秒");
            AutomationProperties.SetName(increase, $"{target.Name}增加十毫秒");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

            Row = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new TextBlock { Text = target.Name, TextWrapping = TextWrapping.Wrap }, status,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children = { decrease, delay, increase,
                            new TextBlock { Text = "毫秒", VerticalAlignment = VerticalAlignment.Center } }
                    }
                }
            };
            decrease.Click += (_, _) => SetValue(appliedDelay - StepMilliseconds);
            increase.Click += (_, _) => SetValue(appliedDelay + StepMilliseconds);
            delay.ValueChanged += (_, args) =>
            {
                if (!double.IsFinite(args.NewValue))
                {
                    SetValue(appliedDelay);
                    return;
                }
                var next = (int)Math.Round(Math.Clamp(args.NewValue, 0, MaximumDelayMilliseconds), MidpointRounding.AwayFromZero);
                if (next != args.NewValue) { SetValue(next); return; }
                if (next == appliedDelay) return;
                try
                {
                    target.ApplyDelay(next);
                    appliedDelay = next;
                    UpdateAdjustments();
                }
                catch (Exception ex) { SetValue(appliedDelay); showError(ex.Message); }
            };
            Update(target.Available, null);
        }

        internal void Update(bool available, string? message)
        {
            Available = available;
            status.Text = string.IsNullOrWhiteSpace(message) ? (available ? "可校准" : "不可用") : message;
            UpdateAdjustments();
        }

        private void SetValue(int milliseconds) => delay.Value = Math.Clamp(milliseconds, 0, MaximumDelayMilliseconds);

        private void UpdateAdjustments()
        {
            delay.IsEnabled = Available;
            decrease.IsEnabled = Available && appliedDelay > 0;
            increase.IsEnabled = Available && appliedDelay < MaximumDelayMilliseconds;
        }
    }
}
