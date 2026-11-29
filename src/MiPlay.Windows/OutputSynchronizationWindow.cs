using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

internal sealed class OutputSynchronizationWindow : Window
{
    private readonly DesktopController controller;
    private readonly OutputSynchronizationSession session;
    private OutputSynchronization draft;
    private readonly ComboBox reference = new() { Header = "基准音响", DisplayMemberPath = "Name", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox target = new() { Header = "调整哪台音响", DisplayMemberPath = "Name", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly NumberBox buffer = new() { Header = "播放缓冲（毫秒）", Minimum = 0, Maximum = 2000, SmallChange = 50, Value = 1000 };
    private readonly TextBlock adjustment = new() { TextWrapping = TextWrapping.Wrap, FontSize = 24 };
    private readonly TextBlock effectiveDelay = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly InfoBar error = new() { Severity = InfoBarSeverity.Error, IsClosable = true };
    private readonly Button start = new() { Content = "播放测试音" };
    private readonly Button stop = new() { Content = "停止" };
    private readonly Button refresh = new() { Content = "刷新设备" };
    private readonly Button save = new() { Content = "保存" };
    private readonly Button reset = new() { Content = "重置" };
    private readonly List<Button> liveButtons = [];
    private readonly DispatcherTimer healthTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Task? operation;
    private Task? stopping;
    private bool busy, closing, updating, dirty;
    private int selectedMask = 3;
    internal FrameworkElement RootElement { get; }
    internal ComboBox ReferenceSelector => reference;
    internal ComboBox TargetSelector => target;
    internal NumberBox BufferEditor => buffer;
    internal OutputSynchronization Draft => draft.Copy();

    internal OutputSynchronizationWindow(DesktopController controller)
    {
        this.controller = controller;
        session = new(controller);
        draft = controller.Synchronization;
        buffer.Value = draft.BufferMilliseconds;
        Title = "MiPlay — 音响同步";
        SystemBackdrop = new MicaBackdrop();
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = Math.Max(1, GetDpiForWindow(handle) / 96d);
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle),
            Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(820 * scale), area.Width - 32);
        var height = Math.Min((int)(850 * scale), area.Height - 32);
        AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));

        var choices = new Grid { ColumnSpacing = 16 };
        choices.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        choices.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        choices.Children.Add(reference); choices.Children.Add(target); Grid.SetColumn(target, 1);
        var listening = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, mask) in new[] { ("仅基准", 1), ("仅调整音响", 2), ("两台一起", 3) })
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => Begin(async () =>
            {
                selectedMask = mask;
                session.Select(mask);
                await SettleAsync("正在切换");
            });
            liveButtons.Add(button); listening.Children.Add(button);
        }
        var nudges = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (var i = 0; i < 3; i++) nudges.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        nudges.RowDefinitions.Add(new() { Height = GridLength.Auto });
        nudges.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var nudgeIndex = 0;
        foreach (var delta in new[] { -50, -10, -1, 1, 10, 50 })
        {
            var button = new Button { Content = $"{(delta < 0 ? "提前" : "延后")} {Math.Abs(delta)} ms", HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => Begin(() => AdjustAsync(delta));
            Grid.SetRow(button, nudgeIndex / 3); Grid.SetColumn(button, nudgeIndex++ % 3);
            liveButtons.Add(button); nudges.Children.Add(button);
        }
        var cancel = new Button { Content = "取消" };
        cancel.Click += async (_, _) => await CloseAsync();
        var advanced = new Expander
        {
            Header = "高级设置", HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = 8, Children =
            {
                buffer,
                effectiveDelay,
                new TextBlock { Text = "增加缓冲可减少网络卡顿。最终延迟 = 播放缓冲 + 延迟调整。", TextWrapping = TextWrapping.Wrap },
                new Expander
                {
                    Header = "使用说明", HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new TextBlock
                    {
                        Text = "保存会停止测试并启用普通投放的多音响同步。取消或关闭窗口会放弃未保存的修改。\n电脑音响的延迟仅作用于 App 内的播放。更换设备或音效后，请重新检查同步。\n手动听音用于对齐节拍，不代表已测得毫秒级精度。",
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }}
        };
        var content = new StackPanel { Spacing = 18, Margin = new Thickness(24), Children =
        {
            new TextBlock { Text = "音响同步", FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            new TextBlock { Text = "调整延迟，让两台音响同时发声。", TextWrapping = TextWrapping.Wrap },
            choices,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { start, stop, refresh } },
            new TextBlock { Text = "测试声音", FontSize = 18 }, listening,
            new TextBlock { Text = "延迟调整", FontSize = 18 }, adjustment,
            new TextBlock { Text = "这台响得晚就提前，响得早就延后。", TextWrapping = TextWrapping.Wrap }, nudges,
            status, error, advanced,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, cancel, reset } },
            new TextBlock { Text = "保存后用于普通投放和家庭影院。", TextWrapping = TextWrapping.Wrap, Opacity = .7 }
        }};
        RootElement = new Grid
        {
            Background = Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] as Brush,
            Children = { new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }
        };
        Content = RootElement;
        start.Click += (_, _) => Begin(StartAsync);
        stop.Click += async (_, _) =>
        {
            try { await StopAsync(); }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        refresh.Click += (_, _) => Begin(async () =>
        {
            await controller.RefreshAsync();
            while (controller.Snapshot.Scanning && !closing) await Task.Delay(50);
            RefreshChoices();
        });
        save.Click += (_, _) => Begin(async () =>
        {
            await session.StopAsync();
            controller.SaveSynchronization(draft);
            dirty = false;
            status.Text = "已保存";
        });
        reset.Click += (_, _) =>
        {
            draft = new(); dirty = true;
            updating = true; buffer.Value = 1000; updating = false;
            status.Text = "已重置，保存后生效";
            UpdateControls();
        };
        buffer.ValueChanged += (_, args) =>
        {
            if (updating || busy || !double.IsFinite(args.NewValue)) return;
            try
            {
                var next = draft with { BufferMilliseconds = (int)Math.Round(args.NewValue) };
                next.Validate(); draft = next; dirty = true;
            }
            catch (Exception ex) { ShowError(ex.Message); }
            updating = true; buffer.Value = draft.BufferMilliseconds; updating = false;
            UpdateControls();
        };
        reference.SelectionChanged += (_, _) => UpdateControls();
        target.SelectionChanged += (_, _) => UpdateControls();
        AppWindow.Closing += (sender, args) => { if (!closing) { args.Cancel = true; _ = CloseAsync(); } };
        healthTimer.Tick += (_, _) =>
        {
            if (busy || !session.Running) return;
            try { session.EnsureHealthy(); }
            catch (Exception ex) { Begin(async () => { await session.StopAsync(); throw new InvalidOperationException(ex.Message); }); }
        };
        RefreshChoices();
        healthTimer.Start();
    }

    internal void RefreshChoices()
    {
        var oldReference = (reference.SelectedItem as SynchronizationOutput)?.Id;
        var oldTarget = (target.SelectedItem as SynchronizationOutput)?.Id;
        var cards = controller.Snapshot.Speakers;
        var outputs = cards.GroupBy(card => string.IsNullOrWhiteSpace(card.GroupId) ? "speaker:" + card.Id : "group:" + card.GroupId)
            .Select(group => new SynchronizationOutput(group.Key,
                (string.IsNullOrWhiteSpace(group.First().GroupName) ? group.First().Name : group.First().GroupName) +
                (group.All(card => card.Online) ? "" : "（离线或成员缺失）"),
                group.Select(card => card.Id).ToArray(), Available: group.All(card => card.Online) &&
                (string.IsNullOrWhiteSpace(group.First().GroupId) || group.Count() >= 2)))
            .ToList();
        // UI validation never enumerates or opens real local outputs.
        if (Program.ValidationReport is null)
            outputs.AddRange(WindowsTheaterLocalOutput.GetPlaybackEndpoints().Select(endpoint =>
                new SynchronizationOutput("local:" + endpoint.Id, "电脑 · " + endpoint.Name, [], endpoint.Id)));
        reference.ItemsSource = outputs;
        target.ItemsSource = outputs;
        reference.SelectedItem = outputs.FirstOrDefault(o => o.Id == oldReference) ?? outputs.FirstOrDefault(o => o.Available);
        target.SelectedItem = outputs.FirstOrDefault(o => o.Id == oldTarget) ?? outputs.FirstOrDefault(o => o.Available && o.Id != (reference.SelectedItem as SynchronizationOutput)?.Id);
        UpdateControls();
    }

    private async Task StartAsync()
    {
        if (reference.SelectedItem is not SynchronizationOutput a || target.SelectedItem is not SynchronizationOutput b)
            throw new InvalidOperationException("请选择基准音响和要调整的音响。");
        var next = draft.Copy();
        foreach (var key in a.Keys.Concat(b.Keys)) next.Corrections!.TryAdd(key, 0);
        status.Text = "正在连接音响…";
        var starting = session.StartAsync(a, b, next);
        UpdateControls();
        await starting;
        draft = next; dirty = true;
        selectedMask = 3;
        await SettleAsync("正在准备测试音");
    }

    internal async Task AdjustAsync(int delta)
    {
        if (target.SelectedItem is not SynchronizationOutput output) return;
        var next = draft.Adjust(output.Keys, delta);
        session.Select(0);
        try { await session.ApplyAsync(next); }
        catch { await session.StopAsync(); throw; }
        draft = next; dirty = true;
        await SettleAsync("正在应用延迟");
    }

    private async Task SettleAsync(string message)
    {
        status.Text = message + "…";
        session.Select(0);
        var maximum = new[] { reference.SelectedItem, target.SelectedItem }.OfType<SynchronizationOutput>()
            .SelectMany(o => o.Keys).Select(key => draft.Resolve(key, draft.BufferMilliseconds)).DefaultIfEmpty(1000).Max();
        await Task.Delay(maximum + 350, session.Token);
        if (closing || !session.Running) return;
        session.EnsureHealthy();
        session.Select(selectedMask);
        status.Text = selectedMask == 1 ? "正在播放测试音 · 仅基准" :
            selectedMask == 2 ? "正在播放测试音 · 仅调整音响" : "正在播放测试音 · 两台一起";
    }

    private void Begin(Func<Task> action)
    {
        if (busy || closing || stopping is { IsCompleted: false }) return;
        operation = RunAsync(action);
    }
    private async Task RunAsync(Func<Task> action)
    {
        busy = true; error.IsOpen = false; UpdateControls();
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            try { await session.StopAsync(); }
            catch (Exception stopError) { if (!closing) ShowError(stopError.Message); }
            if (!closing) ShowError(ex.Message);
        }
        finally { busy = false; if (!closing) UpdateControls(); }
    }
    private void ShowError(string message) { error.Message = message; error.IsOpen = true; }

    private void UpdateControls()
    {
        var a = reference.SelectedItem as SynchronizationOutput;
        var b = target.SelectedItem as SynchronizationOutput;
        reference.IsEnabled = target.IsEnabled = refresh.IsEnabled = buffer.IsEnabled = reset.IsEnabled = !busy && !session.Running;
        start.IsEnabled = !busy && !session.Running && a is { Available: true } && b is { Available: true } && a.Id != b.Id;
        stop.IsEnabled = session.Running;
        save.IsEnabled = !busy && dirty;
        foreach (var button in liveButtons) button.IsEnabled = !busy && session.Running;
        var corrections = b?.Keys.Select(key => draft.Corrections?.GetValueOrDefault(key) ?? 0).Distinct().ToArray() ?? [];
        adjustment.Text = b is null ? "请选择要调整的音响" : corrections.Length > 1
            ? "组合成员不同" : $"{corrections.FirstOrDefault():+0;-0;0} ms";
        effectiveDelay.Text = b is null ? "请选择要调整的音响" :
            $"最终延迟：{string.Join(" / ", b.Keys.Select(key => draft.Resolve(key, draft.BufferMilliseconds)).Distinct())} ms";
        if (corrections.Length > 1)
            effectiveDelay.Text += $"\n各成员调整：{string.Join(" / ", corrections.Select(value => $"{value:+0;-0;0}"))} ms";
    }

    internal Task StopAsync() => stopping is { IsCompleted: false } ? stopping : stopping = StopCoreAsync();

    private async Task StopCoreAsync()
    {
        session.Cancel();
        if (operation is not null) await operation;
        await session.StopAsync();
        if (!closing) { status.Text = "已停止"; UpdateControls(); }
    }
    internal async Task CloseAsync()
    {
        if (closing) return;
        closing = true;
        healthTimer.Stop();
        try { await StopAsync(); await session.DisposeAsync(); }
        finally { Close(); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);
}
