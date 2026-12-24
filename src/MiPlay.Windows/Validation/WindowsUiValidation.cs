using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using WinRT.Interop;
using MiPlay.Core.Audio;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;
using MiPlay.Windows.ViewModels;
using MiPlay.Windows.Unified;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Validation;

/// <summary>Explicit opt-in native UI regression: synthetic devices, no sockets or audio capture.</summary>
internal static class WindowsUiValidation
{
    private static readonly List<PreviewSession> Sessions = [];
    private static readonly List<string> Checks = [];
    private static int theaterEncoderStarts;
    private static NoAudioPlatform? audio;
    private static string? profileDirectory;
    private static PreviewDiscovery? previewDiscovery;
    private static DateTimeOffset discoveryTime = DateTimeOffset.UtcNow;

    internal static DesktopController CreateController(out IDesktopAudioPlatform platform, out DesktopStore store)
    {
        var directory = Path.Combine(Path.GetDirectoryName(Program.ValidationReport!)!, "profiles", Guid.NewGuid().ToString("N"));
        profileDirectory = directory;
        platform = audio = new NoAudioPlatform();
        store = new DesktopStore(directory);
        return new DesktopController(platform, previewDiscovery = new PreviewDiscovery(), store,
            () => { var session = new PreviewSession(); Sessions.Add(session); return session; }, () => "synthetic-test-encoder",
            now: () => discoveryTime, theaterEncoderFactory: new PreviewEncoderFactory());
    }

    internal static async Task RunAsync(MainWindow window, WindowsViewModel vm, DesktopController controller,
        string report, Func<Task> exit)
    {
        string? failure = null;
        try
        {
            await controller.RefreshAsync();
            await Until(() => window.Outputs is not null && vm.Items.Count == 2 && window.RootElement.IsLoaded);
            var outputs = window.Outputs!;
            await outputs.RefreshAsync();
            var editor = window.OpenTheater()!;
            editor.AppWindow.Hide();
            await ValidateTrackLoudnessAsync(window, editor, report);
            await ValidateCaptureDiagnosticsAsync(window, editor);
            var rawCapture = ConfigureSyntheticTheaterCapture(editor);
            var captureFormat = (ComboBox)editor.RootElement.FindName("CaptureFormat");
            captureFormat.SelectedIndex = (int)MiPlay.Platform.Windows.TheaterCaptureMode.Exclusive51;
            window.RootElement.UpdateLayout();
            var modes = (SelectorBar)window.RootElement.FindName("ModeSelector");
            var theaterEdit = (Button)window.RootElement.FindName("TheaterEdit");
            var picker = (UnifiedOutputsControl)window.RootElement.FindName("SharedOutputPicker");
            var shared = new[] { "PlaybackHeader", "MediaDetails", "SharedInput", "AudioSourceCombo", "ModeSelector", "SharedOutputPicker" }
                .Select(name => (FrameworkElement)window.RootElement.FindName(name)).ToArray();
            global::Windows.Foundation.Rect[] SharedBounds()
            {
                window.RootElement.UpdateLayout();
                return shared.Take(5).Select(element => element.TransformToVisual(window.RootElement).TransformBounds(
                    new global::Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight))).ToArray();
            }
            var idleBounds = SharedBounds();
            var rows = outputs.Groups.SelectMany(group => group.Rows).ToArray();
            var pair = rows.Single(row => row.Name == "客厅立体声");
            var single = rows.Single(row => row.Name == "书房音箱");
            Check(rows.Length == 2 && rows.Count(row => row.Name == "客厅立体声") == 1,
                "在线音响优先，原生立体声组合只显示一行，不重复列出左右成员");
            Check(!outputs.IsPlaying && Sessions.Count == 0 && rows.All(row => !row.IsSelected), "启动恢复配置但不自动投放");
            modes.SelectedItem = modes.Items[1];
            Check(ReferenceEquals(shared.Last(), picker) && idleBounds.SequenceEqual(SharedBounds()) &&
                outputs.Mode == UnifiedPlaybackMode.Cinema && Sessions.Count == 0, "两种模式共用同一选择器，切换不采集、不投放且公共区域保持位置");
            var modeRow = window.RootElement.FindName("ModeActions");
            Check(ReferenceEquals(VisualTreeHelper.GetParent(modes), modeRow) &&
                ReferenceEquals(VisualTreeHelper.GetParent(theaterEdit), modeRow) && theaterEdit.Visibility == Visibility.Visible,
                "影院音源入口与模式选择并排，位于设备列表上方");
            Check(rows.All(row => row.ChannelSummary.Contains("立体声")), "未配置影院声道的设备默认立体声");
            modes.SelectedItem = modes.Items[0];
            Check(theaterEdit.Visibility == Visibility.Collapsed, "普通模式隐藏影院专用入口");
            await Until(() => Find<CheckBox>(picker).Any(box => ReferenceEquals(box.DataContext, pair)));
            var idleState = Find<TextBlock>(picker).Single(text => text.Name == "OutputState" && ReferenceEquals(text.DataContext, single));
            Check(idleState.Visibility == Visibility.Collapsed, "设备列表省略空闲设备的重复在线文案");
            var pairBox = Find<CheckBox>(picker).Single(box => ReferenceEquals(box.DataContext, pair));
            pairBox.IsChecked = true;
            Check(pair.IsSelected && Sessions.Count == 0 && !controller.Snapshot.TheaterActive, "真实复选框只保存选择，开始前不打开采集或连接音响");
            await outputs.RefreshAsync();
            Check(ReferenceEquals(pair, outputs.Groups.SelectMany(group => group.Rows).Single(row => row.Key == pair.Key)) && pair.IsSelected,
                "刷新按设备ID保留对象和已选状态");
            audio!.SimulateApplication = true;
            var start = (Button)window.RootElement.FindName("StartOutputsButton");
            Check(start.Command is not null && start.Command.CanExecute(null), "开始投放按钮绑定可用");
            start.Command!.Execute(null);
            await Until(() => outputs.IsPlaying && !outputs.IsBusy && Sessions.Count == 2);
            Check(Sessions.All(session => session.Request is not null) && !controller.Snapshot.SuppressOrdinaryMedia,
                "普通模式启动两个组合成员，共享音频并保留歌曲信息");
            var source = (ComboBox)window.RootElement.FindName("AudioSourceCombo");
            Check(!source.IsEnabled, "播放期间锁定采集来源");
            var initialSessions = Sessions.ToArray();
            modes.SelectedItem = modes.Items[1];
            Check(outputs.HasPendingMode && initialSessions.All(session => !session.Disposed) && pair.IsSelected,
                "播放中切换模式保留选择和原会话，应用前不中断");
            await ValidateFixedModeActionsAsync(window, outputs, report);
            modes.SelectedItem = modes.Items[0];
            await Task.Delay(80);
            Check(!outputs.HasPendingMode && pair.IsSelected && Sessions.Count == initialSessions.Length && initialSessions.All(session => !session.Disposed) &&
                ((Button)window.RootElement.FindName("ApplyOutputsButton")).Visibility == Visibility.Collapsed &&
                ((Button)window.QuickControl.RootElement.FindName("QuickApplyOutputsButton")).Visibility == Visibility.Collapsed,
                "切回当前模式隐藏主窗和浮窗应用按钮，保留选择与现有播放");
            var pairOptions = Find<ToggleButton>(picker).Single(button => button.Name == "OutputOptions" && ReferenceEquals(button.DataContext, pair));
            await ValidateOutputMotionAsync(picker, pairOptions, window.RootElement, "主窗口");
            var volume = Find<Slider>(picker).Single(slider => slider.Name == "OutputVolume" && ReferenceEquals(slider.DataContext, pair));
            volume.Value = 41;
            await Until(() => initialSessions.All(session => session.ReceiverVolume == 41));
            var delay = Find<DelayEditor>(picker).Single(box => box.Name == "OutputDelay" && ReferenceEquals(box.DataContext, pair));
            ValidateCompactOutput(pairOptions, delay, window.RootElement, "主窗口");
            delay.Value = 500;
            await Until(() => initialSessions.All(session => session.Delay == 500));
            var delayInput = (TextBox)delay.FindName("DelayInput");
            delayInput.Text = "1150";
            await Task.Delay(80);
            Check(pair.Delay == 500 && initialSessions.All(session => session.Delay == 500), "延迟输入草稿不随键入立即修改播放");
            Check(delay.CommitDraft(), "整数延迟输入可提交");
            await Until(() => initialSessions.All(session => session.Delay == 1150));
            await outputs.RefreshAsync();
            Check(pair.Delay == 1150 && delay.Value == 1150 && delayInput.Text == "1150", "1150毫秒经真实控件、保存和刷新后保持精确值");
            var delaySlider = (Slider)delay.FindName("DelaySlider");
            Check(delaySlider.Minimum == 0 && delaySlider.Maximum == 2000 && delaySlider.StepFrequency == 10 && delaySlider.Value == 1150,
                "延迟滑块覆盖0至2000毫秒，以10毫秒为一档");
            var earlier = Find<Button>(delay).Single(button => button.Content is "−");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(earlier)).Invoke();
            await Until(() => initialSessions.All(session => session.Delay == 1140));
            var later = Find<Button>(delay).Single(button => button.Content is "+");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(later)).Invoke();
            await Until(() => initialSessions.All(session => session.Delay == 1150));
            Check(delay.Value == 1150, "滑块左右减加按钮每次调整10毫秒");
            delaySlider.Value = 1200;
            await Until(() => pair.Delay == 1200 && initialSessions.All(session => session.Delay == 1200));
            Check(delay.Value == 1200 && delayInput.Text == "1200", "滑块拖动同步到精确输入与现有会话");
            delayInput.Text = "1151";
            Check(delay.CommitDraft(), "精确输入允许非10倍数的整数延迟");
            await Until(() => initialSessions.All(session => session.Delay == 1151));
            await outputs.RefreshAsync();
            Check(pair.Delay == 1151 && delay.Value == 1151 && delayInput.Text == "1151" && delaySlider.Value == 1150,
                "手输1151毫秒保存后保留精度，滑块只显示最近一档而不反写取整");
            var pairSummary = Find<StackPanel>(picker).Single(panel => panel.Name == "OutputSummary" && ReferenceEquals(panel.DataContext, pair));
            var summaryLabels = Find<TextBlock>(pairSummary).Where(text => text.Name is "OutputVolumeValue" or "OutputDelayValue")
                .Select(text => text.Text).ToArray();
            Check(summaryLabels.SequenceEqual(new[] { "41%", "1151 ms" }) && Find<FontIcon>(pairSummary).Count() == 2,
                "平铺设备行实时显示百分比音量和毫秒延迟");
            delayInput.Text = "2500";
            Check(!delay.CommitDraft() && delay.Value == 1151 && delayInput.Text == "1151", "无效延迟不写入，恢复已应用数值");
            var hint = (TextBlock)delay.FindName("InputHint");
            Check(hint.Visibility == Visibility.Visible && hint.Text.Contains("0–2000") && delay.CommitDraft() &&
                hint.Visibility == Visibility.Collapsed, "紧凑延迟栏只在输入不合法时显示提示");
            Check(initialSessions.All(session => !session.Disposed), "音量和延迟在真实控件中实时调整，组合成员无需重连");
            single.IsSelected = true;
            await Until(() => !outputs.IsBusy && Sessions.Count == 3);
            var singleSession = Sessions.Last();
            Check(initialSessions.All(session => !session.Disposed), "播放中加入另一音响，已有组合继续播放");
            pairBox.IsChecked = false;
            await Until(() => initialSessions.All(session => session.Disposed) && !outputs.IsBusy);
            Check(!singleSession.Disposed && outputs.IsPlaying, "移除组合只释放左右成员，其他输出继续播放");
            pairBox.IsChecked = true;
            await Until(() => Sessions.Count == 5 && !outputs.IsBusy);
            Check(!singleSession.Disposed, "重新勾选组合在同一共享时间轴加入，不重启存活设备");
            await SaveImageAsync(window.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "unified-playing.png"));
            var stop = (Button)window.RootElement.FindName("StopAllButton");
            stop.Command!.Execute(null);
            await Until(() => !outputs.IsPlaying && !outputs.IsBusy && Sessions.All(session => session.Disposed));
            Check(pair.IsSelected && single.IsSelected && source.IsEnabled, "全部停止释放采集和会话，同时保留所选设备");
            previewDiscovery!.SingleOnline = false;
            discoveryTime += TimeSpan.FromSeconds(20);
            await outputs.RefreshAsync();
            var history = outputs.Groups.Last();
            Check(history.Rows.Any(row => row.Key == single.Key) && !history.IsExpanded && single.IsSelected && !single.IsOnline,
                "离线历史置于末组并默认折叠，原选择继续保留");
            window.RootElement.UpdateLayout();
            var historyPanel = Find<Expander>(picker).Single(control => control.Name == "HistoryGroup");
            Check(!historyPanel.IsExpanded && !Find<Expander>(picker).Any(control => control.Visibility == Visibility.Visible &&
                control.Name != "HistoryGroup"), "在线设备采用平铺行，仅历史设备保留折叠");
            previewDiscovery.SingleOnline = true;
            previewDiscovery.SingleName = "书房音箱（更名）";
            await outputs.RefreshAsync();
            Check(single.IsOnline && single.Name == "书房音箱（更名）" &&
                ReferenceEquals(single, outputs.Groups.SelectMany(group => group.Rows).Single(row => row.Key == single.Key)),
                "历史设备重连和更名按ID恢复原行与选择");
            Check(rawCapture.OpenCalls == 0 && audio.CaptureCalls == 0,
                "普通网络模式不启动影院原始端点入口，模拟传输不访问真实音频");
            modes.SelectedItem = modes.Items[1];
            await outputs.StartStopAsync();
            Check(outputs.IsPlaying && !controller.Snapshot.SuppressOrdinaryMedia && pair.IsSelected && single.IsSelected,
                "影院使用同一份选择开始播放，并保留歌曲信息转发");
            modes.SelectedItem = modes.Items[0];
            var beforeApply = Sessions.Count;
            var apply = (Button)window.RootElement.FindName("ApplyOutputsButton");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(apply)).Invoke();
            await Until(() => outputs.IsPlaying && !outputs.IsBusy && !outputs.HasPendingMode && Sessions.Count == beforeApply + 3);
            Check(!controller.Snapshot.SuppressOrdinaryMedia && pair.IsSelected && single.IsSelected,
                "固定工具栏应用模式后保留所选设备，启动普通投放并恢复媒体信息");
            await outputs.StartStopAsync();
            await Until(() => source.IsEnabled);
            await vm.RefreshAudioSourcesAsync();
            source.SelectedItem = vm.AudioSources.Single(item => item.ProcessId == 42);
            await Until(() => controller.Snapshot.AudioSource?.ProcessId == 42);
            using (var inputTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await using (var samples = MiPlay.Platform.Windows.WindowsTheaterApplicationCapture.ReadAsync(
                audio, vm.SelectedAudioSource, 0, TheaterSurroundMode.Original, _ => { }, inputTimeout.Token).GetAsyncEnumerator())
            {
                Check(await samples.MoveNextAsync() && samples.Current.FrameCount == PcmFrameFormat.MiPlayAac.SamplesPerFrame &&
                    audio.ApplicationCapture?.Selection is CaptureSelection.Process { ProcessId: 42, IncludeChildren: true },
                    "公共应用输入按进程树进入48kHz音频总线");
            }
            source.SelectedIndex = 0;
            await Until(() => controller.Snapshot.AudioSource is null);
            editor.AppWindow.Hide();
            var localSinks = new Dictionary<string, PreviewLocalSink>();
            editor.UnifiedPlaybackEndpoints = () => [new("local-a", "电脑扬声器（模拟）"), new("local-b", "USB 音频（模拟）")];
            editor.UnifiedLocalFactory = settings => localSinks[settings.EndpointId] = new PreviewLocalSink(settings);
            await outputs.RefreshAsync();
            outputs.ShowLocalOutputs = true;
            var localRows = outputs.Groups.Single(group => group.Key == "local").Rows.Where(row => row.Key is "local:local-a" or "local:local-b").ToArray();
            pair.IsSelected = single.IsSelected = false;
            foreach (var row in localRows) row.IsSelected = true;
            var ordinaryCaptureCalls = audio.SyntheticCaptureCalls;
            var captureDetails = (TextBlock)editor.RootElement.FindName("CaptureDetails");
            captureDetails.Text = "";
            modes.SelectedItem = modes.Items[1];
            await outputs.StartStopAsync();
            await Until(() => Volatile.Read(ref rawCapture.Blocks) > 0 && localSinks.Count == 2 && localSinks.Values.All(sink => sink.Blocks > 0));
            Check(rawCapture.OpenCalls == 1 && rawCapture.EndpointId == "test" &&
                rawCapture.FirstBlock is { Channels.Count: 8, FrameCount: 960 } firstRawBlock &&
                firstRawBlock.InterleavedSamples.Take(8).SequenceEqual(Enumerable.Range(1, 8).Select(channel => .01f * channel)) &&
                localSinks.Values.All(sink => sink.FirstBlock?.Channels.Count == 8) &&
                audio.SyntheticCaptureCalls == ordinaryCaptureCalls && audio.CaptureCalls == 0,
                "影院跟随所选播放端时，模拟八声道PCM进入总线和本地输出，不经过立体声适配器");
            await Until(() => captureDetails.Text.Contains("采集断续 6"));
            Check(captureDetails.Text.Contains("输入标记 1"), "从单应用回到系统音源后，影院播放期间仍更新采集诊断");
            await outputs.StartStopAsync();
            Check(localSinks.Values.All(sink => sink.Disposed), "影院原始多声道验证停止后释放全部合成本地输出");
            modes.SelectedItem = modes.Items[0];
            await outputs.StartStopAsync();
            await Until(() => localSinks.Count == 2 && localSinks.Values.All(sink => sink.Blocks > 0) && audio.SyntheticCaptureCalls > ordinaryCaptureCalls);
            Check(audio.ApplicationCapture?.Selection is CaptureSelection.SystemMix { EndpointId: "test" } && rawCapture.OpenCalls == 1,
                "本地多输出使用已选系统采集设备，不启用额外隐式监听");
            Check(localSinks.Values.Select(sink => sink.LastSample).Distinct().Count() == 1,
                "两个本地输出同时收到同一PCM时间轴，分别保有播放缓冲");
            outputs.ShowLocalOutputs = false;
            Check(outputs.Groups.Single(group => group.Key == "local").Rows.Count == 2,
                "关闭电脑设备开关仍显示已选输出，避免隐藏正在发声的设备");
            localRows[0].Volume = 37;
            localRows[0].Delay = 720;
            await outputs.WaitForIdleAsync();
            var changedSink = localSinks[localRows[0].Key[6..]];
            Check(changedSink.Volume == 37 && changedSink.Delay == 720 && localSinks.Values.All(sink => !sink.Disposed),
                "每个本地设备独立音量和延迟，无需重建其他输出");
            localRows[0].IsSelected = false;
            await outputs.WaitForIdleAsync();
            Check(changedSink.Disposed && localSinks.Values.Count(sink => !sink.Disposed) == 1,
                "取消一个本地设备只释放该设备，另一设备继续播放");
            await outputs.StartStopAsync();
            Check(localSinks.Values.All(sink => sink.Disposed), "停止本地多输出释放全部渲染器和采集");
            pair.IsSelected = true;
            await ValidateLiveModeSwitchAsync(window, editor, outputs, modes, controller, rawCapture, localSinks,
                pair, localRows.Single(row => row.IsSelected));
            foreach (var row in localRows) row.IsSelected = false;
            pair.IsSelected = true;
            source.SelectedIndex = 0;
            await Until(() => controller.Snapshot.AudioSource is null);
            Check(audio.SyntheticCaptureCalls >= 1 && audio.CaptureCalls == 0, "播放验证仅使用合成采集，未打开真实音频设备");
            modes.SelectedItem = modes.Items[1];
            pair.EditChannelsCommand.Execute(null);
            IEnumerable<T> Popups<T>() where T : DependencyObject => VisualTreeHelper.GetOpenPopupsForXamlRoot(window.RootElement.XamlRoot)
                .Where(popup => popup.Child is not null).SelectMany(popup => Find<T>(popup.Child));
            await Until(() => Popups<CheckBox>().Any(box => box.Content is string title && title.StartsWith("默认立体声")));
            Check(!editor.AppWindow.IsVisible && Popups<CheckBox>().Any(box => box.IsChecked == true && box.Content is string title && title.StartsWith("默认立体声")),
                "逐设备声道对话框直接在主窗口打开，默认自动下混，不打开第二个音响选择器");
            var saveChannels = Popups<Button>().Single(button => button.Name == "PrimaryButton");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(saveChannels)).Invoke();
            await Until(() => !Popups<Button>().Any(button => button.Name == "PrimaryButton"));
            Check(pair.ChannelSummary.Contains("默认立体声"), "保存默认声道后保持自动下混标记");
            modes.SelectedItem = modes.Items[0];
            await ValidateDesktopParityAsync(window, vm, controller, report);
            Check(!outputs.HasError && !vm.HasError, "统一选择器和原有设置均无界面错误");
            PostMessage(WindowNative.GetWindowHandle(window), 0x0010, 0, 0);
            await Until(() => !window.AppWindow.IsVisible);
            Check(true, "关闭窗口隐藏到通知区，统一选择仍保留");
            window.ShowAndActivate();
            await Until(() => window.AppWindow.IsVisible);
            if (window.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Minimize();
                window.ShowAndActivate();
                await Until(() => presenter.State != OverlappedPresenterState.Minimized);
                Check(true, "通知区恢复可重新显示最小化窗口");
            }
        }
        catch (Exception e) { failure = e.ToString(); Environment.ExitCode = 1; }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
            {
                passed = failure is null, checks = Checks, failure,
                captureCalls = audio?.CaptureCalls, syntheticCaptures = audio?.SyntheticCaptureCalls, syntheticSessions = Sessions.Count,
                screenshot = Path.ChangeExtension(report, ".png"), settingsScreenshot = SettingsScreenshot(report)
            }, new JsonSerializerOptions { WriteIndented = true }));
            await exit();
        }
    }

    private static async Task ValidateTrackLoudnessAsync(MainWindow window, TheaterWindow editor, string report)
    {
        var processor = editor.LoudnessProcessor;
        var original = processor.ExportState().Options;
        var toggle = (ToggleSwitch)editor.RootElement.FindName("LoudnessEnabled");
        var kind = (ComboBox)editor.RootElement.FindName("LoudnessKind");
        var multi = (ComboBox)editor.RootElement.FindName("MultichannelPreset");
        var input = (TextBox)editor.RootElement.FindName("LoudnessGain");
        var editorRoot = editor.RootElement;
        var apply = (Button)editorRoot.FindName("LoudnessApply");
        var originalSize = editor.AppWindow.Size;
        try
        {
            Check(!toggle.IsOn && processor.ExportState().Options is { StereoPresetDb: 0, MultichannelPresetDb: 6 },
                "曲目响度默认关闭，基础增益0dB，手选多声道预设6dB");
            processor.UpdateTrack(new("ui-track-loudness", "曲目响度测试", 0, 180, true));
            toggle.IsOn = true;
            kind.SelectedIndex = 2;
            Check(processor.Current is { Enabled: true, Kind: TrackLoudnessKind.Multichannel, GainDb: 6 },
                "启用和本曲类型实际连接固定增益处理器");
            input.Text = "3.2";
            Check(processor.Current.GainDb == 6, "本曲增益输入是草稿，键入不会立即改变音量");
            Check(editor.CommitLoudnessGain() && Math.Abs(processor.Current.GainDb - 3.2) < .0001,
                "本曲输入提交保留0.1dB精度");
            var plus = (Button)editor.RootElement.FindName("LoudnessLater");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(plus)).Invoke();
            await Until(() => Math.Abs(processor.Current.GainDb - 4.2) < .0001);
            Check(Math.Abs(processor.Current.GainDb - 4.2) < .0001, "本曲增益加号每次增加1dB");
            input.Text = "99";
            Check(!editor.CommitLoudnessGain() && Math.Abs(processor.Current.GainDb - 4.2) < .0001,
                "超出范围的增益不会应用或悄悄夹到最大值");
            var automatic = (Button)editor.RootElement.FindName("LoudnessAutomatic");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(automatic)).Invoke();
            await Until(() => processor.Current.GainDb == 6);
            multi.SelectedIndex = 3;
            Check(processor.Current.GainDb == 6 && processor.ExportState().Options.MultichannelPresetDb == 9,
                "修改首次多声道预设只改变后续曲目，当前曲目继续固定6dB");
            input.Text = "6.0";
            editor.ShowAndActivate();
            await Task.Delay(100);
            var scroll = (ScrollViewer)editorRoot.FindName("TheaterScroll");
            scroll.ChangeView(null, 0, null, disableAnimation: true);
            editorRoot.UpdateLayout();
            await Until(() => scroll.VerticalOffset < 1 && apply.ActualWidth > 0);
            Check(Bounds(toggle, editorRoot).Y < Bounds(input, editorRoot).Y &&
                Bounds(apply, editorRoot).Bottom <= Bounds(multi, editorRoot).Y,
                "进入影院设置即看到响度开关和本曲操作，预设排在本曲下方");
            await SaveImageAsync(editorRoot, Path.Combine(Path.GetDirectoryName(report)!, "track-loudness.png"));
            var scale = editorRoot.XamlRoot.RasterizationScale;
            editor.AppWindow.Resize(new((int)Math.Round(400 * scale), originalSize.Height));
            await Until(() => editorRoot.ActualWidth is > 0 and <= 410);
            editorRoot.UpdateLayout();
            Check(Bounds(apply, editorRoot).Right <= editorRoot.ActualWidth &&
                Bounds(input, editorRoot).Right <= editorRoot.ActualWidth && apply.ActualHeight >= 32,
                "影院窄窗仍完整显示本曲增益、应用按钮，保留点击高度");
            await SaveImageAsync(editorRoot, Path.Combine(Path.GetDirectoryName(report)!, "track-loudness-narrow.png"));
            Check(input is TextBox && processor.Current.GainDb == 6, "增益使用普通文本框，滚轮没有数字微调行为");
        }
        finally
        {
            toggle.IsOn = false;
            multi.SelectedIndex = 2;
            processor.SetOptions(original);
            processor.EndSession();
            editor.BindLoudnessMedia(((NowPlayingCard)window.RootElement.FindName("MediaCard")).ViewModel!);
            editor.AppWindow.Resize(originalSize);
            editor.AppWindow.Hide();
        }
    }

    private static async Task ValidateCaptureDiagnosticsAsync(MainWindow window, TheaterWindow editor)
    {
        var capture = ConfigureSyntheticTheaterCapture(editor);
        var panel = (Expander)editor.RootElement.FindName("CaptureOptions");
        var meter = (Button)editor.RootElement.FindName("Meter");
        var details = (TextBlock)editor.RootElement.FindName("CaptureDetails");
        try
        {
            editor.ShowAndActivate();
            panel.IsExpanded = true;
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(meter)).Invoke();
            await Until(() => Volatile.Read(ref capture.Blocks) > 0 && details.Text.Contains("采集断续 6"));
            Check(details.Text.Contains("输入标记 1") && details.Text.Contains("缓冲丢包 2") && details.Text.Contains("采集重开 3"),
                "音源检测区分输入断续标记、缓冲丢包和采集重开");
        }
        finally
        {
            await editor.StopInputDetectionAsync();
            panel.IsExpanded = false;
            editor.AppWindow.Hide();
            window.ShowAndActivate();
        }
    }

    private static SyntheticTheaterCapture ConfigureSyntheticTheaterCapture(TheaterWindow editor)
    {
        var capture = new SyntheticTheaterCapture();
        editor.UnifiedSystemCapture = capture.ReadAsync;
        editor.UnifiedSceneCapture = (endpoint, scene, notify, routed) => capture.ReadSceneAsync(endpoint, scene, notify, routed);
        editor.ReadSource = (endpoint, strength, notify, mode, token, surround) =>
            capture.ReadAsync(endpoint, strength, notify, mode, token, surround, false);
        return capture;
    }

    private static async Task ValidateLiveModeSwitchAsync(MainWindow window, TheaterWindow editor, UnifiedOutputsViewModel outputs,
        SelectorBar modes, DesktopController controller, SyntheticTheaterCapture capture,
        Dictionary<string, PreviewLocalSink> localSinks, UnifiedOutputRow pairRow, UnifiedOutputRow localRow)
    {
        var endpoint = (ComboBox)editor.RootElement.FindName("Endpoint");
        var format = (ComboBox)editor.RootElement.FindName("CaptureFormat");
        var surroundMode = (ComboBox)editor.RootElement.FindName("Mode");
        var detection = (ComboBox)editor.RootElement.FindName("AutoDetection");
        var strength = (Slider)editor.RootElement.FindName("Strength");
        var previousEndpoint = endpoint.SelectedItem;
        var previousFormat = format.SelectedIndex;
        var previousSurroundMode = surroundMode.SelectedIndex;
        var previousStrength = strength.Value;
        var previousOutput = controller.Snapshot.FixedOutputDevice;
        var opens = Volatile.Read(ref capture.OpenCalls);
        var ordinaryOpens = audio!.SyntheticCaptureCalls;
        controller.SetFixedOutputDevice(audio.GetDefaultOutputDevice());
        endpoint.SelectedItem = null;
        format.SelectedIndex = (int)MiPlay.Platform.Windows.TheaterCaptureMode.EndpointFormat;
        surroundMode.SelectedIndex = (int)TheaterSurroundMode.Original;
        Volatile.Write(ref capture.SurroundProbe, true);
        try
        {
            // The fake network transport does not subscribe to AAC. Exercise actual synthetic PCM
            // through the local-only drain, then exercise the network group's lifetime separately.
            pairRow.IsSelected = false;
            await outputs.StartStopAsync();
            Check(outputs.IsPlaying && localSinks.TryGetValue(localRow.Key[6..], out _),
                $"同一端点启动本地平滑切换验证：{outputs.Error}");
            var monitor = localSinks[localRow.Key[6..]];
            await Until(() => !monitor.Disposed && Volatile.Read(ref monitor.Blocks) > 0);
            var initialSample = Volatile.Read(ref monitor.LastSample);
            await ValidateStandardGainAsync(window, monitor);

            modes.SelectedItem = modes.Items[1];
            Check(outputs.HasPendingMode && !outputs.PendingModeHint.Contains("重新投放"),
                "相同输入和格式时，普通与影院模式提示可在投送中切换");
            await outputs.ApplyModeAsync();
            await Until(() => Volatile.Read(ref monitor.LastCinemaWeight) == 1);
            await Until(() => Math.Abs(Volatile.Read(ref monitor.FrontOutputRatio) - 1) < .0001f);
            Check(true, "影院原始声道不受普通模式音量补偿影响");
            Check(surroundMode.IsEnabled && !endpoint.IsEnabled && !format.IsEnabled,
                "播放期间可编辑声道处理，采集端点与格式保持锁定");
            Check(Volatile.Read(ref monitor.LastRearRms) < .000001f,
                "原始声源模式保留合成7.1素材中的静音后方声道");
            pairRow.IsSelected = true;
            await outputs.WaitForIdleAsync();
            Check(outputs.HasPendingMode && outputs.PendingModeHint.Contains("重新投放"),
                "仅电脑播放时加入首个网络输出提示需重新投放");
            await ValidateLiveChannelDialogAsync(window, outputs, localRow, monitor);
            Check(outputs.HasPendingMode, "声道试听不清除其他输出需要重新投放的提示");
            pairRow.IsSelected = false;
            await outputs.WaitForIdleAsync();
            Check(!outputs.HasPendingMode, "撤选尚未加入的输出后取消待应用状态");
            Check(!outputs.HasPendingMode && !monitor.SampleGap && !monitor.Disposed &&
                ReferenceEquals(localSinks[localRow.Key[6..]], monitor) && Volatile.Read(ref capture.OpenCalls) == opens + 1,
                "声道试听和取消不重建电脑输出与采集，不打断采样时间轴");

            strength.Value = 100;
            var beforeEnable = Volatile.Read(ref monitor.Blocks);
            surroundMode.SelectedIndex = (int)TheaterSurroundMode.All;
            await Until(() => Volatile.Read(ref monitor.Blocks) >= beforeEnable + 4 &&
                Volatile.Read(ref monitor.LastRearRms) > .004f);
            Check(strength.IsEnabled && strength.Visibility == Visibility.Visible,
                "播放中切到均处理立即启用环绕强度，无需应用或重新投放");
            var strongRms = Volatile.Read(ref monitor.LastRearRms);
            var originalFrontRms = Volatile.Read(ref monitor.LastFrontRms);
            var observedBlocks = Volatile.Read(ref monitor.Blocks);
            strength.Value = 20;
            await Until(() => Volatile.Read(ref monitor.Blocks) >= observedBlocks + 4 &&
                Volatile.Read(ref monitor.LastRearRms) < strongRms * .35f);
            Check(Volatile.Read(ref monitor.LastRearRms) > .0005f &&
                Math.Abs(Volatile.Read(ref monitor.LastFrontRms) - originalFrontRms) < .00001f,
                "环绕强度从100实时降至20只减弱后方环境声，前置原信号保持不变");
            await Until(() => SavedSurround(TheaterSurroundMode.All, .2f));
            Check(SavedSurround(TheaterSurroundMode.All, .2f), "实时声道处理和环绕强度自动保存到独立验证配置");

            var allRearRms = Volatile.Read(ref monitor.LastRearRms);
            var inputLevels = (TextBlock)editor.RootElement.FindName("ChannelLevels");
            var processedLevels = (TextBlock)editor.RootElement.FindName("ProcessedLevels");
            var probeMedia = new MiPlay.Windows.Media.NowPlayingViewModel();
            editor.BindLoudnessMedia(probeMedia);
            probeMedia.Apply(new(new("ui-surround", "合成曲目 A", "合成歌手", "合成专辑", 180), "测试播放器", 0, true));
            surroundMode.SelectedIndex = (int)TheaterSurroundMode.Automatic;
            Check(detection.Visibility == Visibility.Visible && detection.IsEnabled &&
                detection.Items.Count == 3 && detection.SelectedIndex == 0,
                "自动模式显示三种可调的判断方式，默认开头判断、原生优先");
            // Both front lanes are active, all six remaining lanes carry zeros. Auto can use
            // full ambience gain on the empty rear pair instead of All's 20% overlay.
            await Until(() => Math.Abs(Volatile.Read(ref monitor.LastRearRms) / allRearRms - 5) < .05f &&
                editor.SourceSummary.Contains("正在补后环绕") && processedLevels.Text.Contains("dBFS"));
            Check(strength.Visibility == Visibility.Visible && strength.IsEnabled &&
                Math.Abs(Volatile.Read(ref monitor.LastFrontRms) - originalFrontRms) < .00001f,
                "自动识别仅前置有声的 7.1 输入，补足后环绕并保留前置电平，强度可调");
            Check(inputLevels.Text.Contains("后左 —") && inputLevels.Text.Contains("后右 —") &&
                !processedLevels.Text.Contains("后左 —") && !processedLevels.Text.Contains("后右 —") &&
                processedLevels.Text.Contains("侧左 —") && processedLevels.Text.Contains("侧右 —"),
                "电平区同时显示原始后方静音、处理后后方有声，侧方保持静音");
            strength.Value = 40;
            await Until(() => Math.Abs(Volatile.Read(ref monitor.LastRearRms) / allRearRms - 10) < .1f);
            Check(Math.Abs(Volatile.Read(ref monitor.LastFrontRms) - originalFrontRms) < .00001f,
                "自动模式强度从 20 调到 40，合成环境声电平翻倍，前置原声保持不变");
            strength.Value = 20;

            // Advance real PCM past the opening and the continuous mode's hold in source time.
            Volatile.Write(ref capture.FastProbe, true);
            var afterOpening = Volatile.Read(ref monitor.LastSample) + 8L * TheaterAudioBlock.SampleRate;
            await Until(() => Volatile.Read(ref monitor.LastSample) >= afterOpening);
            Volatile.Write(ref capture.SurroundProbe, false);
            await Until(() => editor.SourceSummary.Contains("未补环绕") &&
                Math.Abs(Volatile.Read(ref monitor.LastRearRms) - .05f) < .00001f);
            Check(inputLevels.Text.Contains("dBFS") && !inputLevels.Text.Contains("后左 —") &&
                processedLevels.Text.Contains("dBFS") && !processedLevels.Text.Contains("后左 —"),
                "曲目 A 在开头之后出现原生 7.1，让出后环绕并保留原声电平");
            Volatile.Write(ref capture.SurroundProbe, true);
            await Until(() => Volatile.Read(ref monitor.LastRearRms) < .000001f &&
                inputLevels.Text.Contains("后左 —") && processedLevels.Text.Contains("后左 —"));
            probeMedia.Apply(probeMedia.Snapshot with { Position = 12 });
            var afterSolo = Volatile.Read(ref monitor.LastSample) + 6L * TheaterAudioBlock.SampleRate;
            await Until(() => Volatile.Read(ref monitor.LastSample) >= afterSolo);
            Check(Volatile.Read(ref monitor.LastRearRms) < .000001f && editor.SourceSummary.Contains("未补环绕"),
                "同曲进度更新后仅前置有声持续六秒，仍不恢复合成后环绕");
            Volatile.Write(ref capture.FastProbe, false);
            probeMedia.Apply(new(new("ui-surround", "合成曲目 B", "合成歌手", "合成专辑", 180), "测试播放器", 0, true));
            await Until(() => Math.Abs(Volatile.Read(ref monitor.LastRearRms) / allRearRms - 5) < .05f &&
                editor.SourceSummary.Contains("正在补后环绕"));
            Check(!monitor.SampleGap && Math.Abs(Volatile.Read(ref monitor.LastFrontRms) - originalFrontRms) < .00001f,
                "同一播放器切到曲目 B 后重新判断并补足后环绕，前置电平与采样时间轴不变");

            foreach (var policy in new[] { TheaterDetectionMode.Locked, TheaterDetectionMode.Continuous, TheaterDetectionMode.TrackStart })
            {
                detection.SelectedIndex = (int)policy;
                await Until(() => SavedSurround(TheaterSurroundMode.Automatic, .2f, policy));
                Check(outputs.IsPlaying && !outputs.HasPendingMode && !monitor.SampleGap && !monitor.Disposed,
                    $"播放中切换判断方式 {policy} 后写入配置，无需重新应用");
            }

            surroundMode.SelectedIndex = (int)TheaterSurroundMode.All;
            await Until(() => Math.Abs(Volatile.Read(ref monitor.LastRearRms) / allRearRms - 1) < .01f);
            surroundMode.SelectedIndex = (int)TheaterSurroundMode.Original;
            await Until(() => Volatile.Read(ref monitor.LastRearRms) < .000001f &&
                editor.SourceSummary.Contains("未补环绕") && processedLevels.Text.Contains("后左 —"));
            Check(strength.Visibility == Visibility.Collapsed, "切回原始声源停止合成，隐藏环绕强度");
            Check(detection.Visibility == Visibility.Collapsed, "原始声源模式隐藏自动判断方式");
            Check(outputs.IsPlaying && !outputs.HasPendingMode && ReferenceEquals(localSinks[localRow.Key[6..]], monitor) &&
                !monitor.Disposed && !monitor.SampleGap && Volatile.Read(ref capture.OpenCalls) == opens + 1 &&
                audio.SyntheticCaptureCalls == ordinaryOpens,
                "实时启停环绕和调节强度保留同一采集与本地输出，连续PCM无采样缺口");
            modes.SelectedItem = modes.Items[0];
            await outputs.ApplyModeAsync();
            await Until(() => Volatile.Read(ref monitor.LastCinemaWeight) == 0);
            await Until(() => Math.Abs(Volatile.Read(ref monitor.FrontOutputRatio) - .630957f) < .0001f);
            Check(true, "切回普通模式后保留 −4 dB 补偿");
            Check(outputs.IsPlaying && !outputs.HasPendingMode && ReferenceEquals(localSinks[localRow.Key[6..]], monitor) &&
                !monitor.Disposed && !monitor.SampleGap && Volatile.Read(ref monitor.LastSample) > initialSample &&
                Volatile.Read(ref capture.OpenCalls) == opens + 1 && audio.SyntheticCaptureCalls == ordinaryOpens,
                "普通与影院来回应用共用一次采集和原电脑音频输出，PCM连续");

            await outputs.StartStopAsync();
            localRow.IsSelected = false;
            pairRow.IsSelected = true;
            var currentSessions = Sessions.Count;
            var encoderStarts = Volatile.Read(ref theaterEncoderStarts);
            await outputs.StartStopAsync();
            Check(outputs.IsPlaying && Sessions.Count == currentSessions + 2,
                $"同一端点启动网络平滑切换验证：{outputs.Error}");
            Check(Volatile.Read(ref theaterEncoderStarts) == encoderStarts + 2,
                "立体声组合只为左右两路启动编码器");
            var pair = Sessions.Skip(currentSessions).ToArray();
            var volumeCalls = pair.Sum(s => s.VolumeCalls);
            modes.SelectedItem = modes.Items[1];
            await outputs.ApplyModeAsync();
            Check(outputs.IsPlaying && !outputs.HasPendingMode && Sessions.Count == currentSessions + 2 &&
                pair.All(session => !session.Disposed), "平滑切到影院保留同一立体声组合会话");
            await ValidateLiveChannelDialogAsync(window, outputs, pairRow, null);
            Check(outputs.IsPlaying && !outputs.HasPendingMode && !((IUnifiedOutputBackend)editor).RequiresApply &&
                Sessions.Count == currentSessions + 2 && pair.All(session => !session.Disposed) &&
                Volatile.Read(ref theaterEncoderStarts) == encoderStarts + 2 && pair.Sum(s => s.VolumeCalls) == volumeCalls,
                "组合声道保存和恢复默认不要求重新应用，保留左右会话、编码器与硬件音量");
            Check(surroundMode.IsEnabled, "网络音响投送期间也可实时修改声道处理");
            surroundMode.SelectedIndex = (int)TheaterSurroundMode.All;
            strength.Value = 65;
            Check(strength.IsEnabled && !outputs.HasPendingMode && !((IUnifiedOutputBackend)editor).RequiresApply,
                "网络投送的环绕参数变更不要求重新应用会话");
            await Until(() => SavedSurround(TheaterSurroundMode.All, .65f));
            surroundMode.SelectedIndex = (int)TheaterSurroundMode.Original;
            Check(outputs.IsPlaying && Sessions.Count == currentSessions + 2 && pair.All(session => !session.Disposed) &&
                Volatile.Read(ref theaterEncoderStarts) == encoderStarts + 2,
                "网络环绕开关和强度变更保留现有组合会话与AAC编码器");
            modes.SelectedItem = modes.Items[0];
            await outputs.ApplyModeAsync();
            Check(outputs.IsPlaying && !outputs.HasPendingMode && Sessions.Count == currentSessions + 2 &&
                pair.All(session => !session.Disposed), "平滑切回普通模式继续复用立体声组合会话");
            Check(pair.Sum(s => s.VolumeCalls) == volumeCalls, "模式热切换不重设音响硬件音量");
        }
        finally
        {
            if (outputs.IsPlaying) await outputs.StartStopAsync();
            editor.BindLoudnessMedia(((NowPlayingCard)window.RootElement.FindName("MediaCard")).ViewModel!);
            pairRow.IsSelected = true;
            localRow.IsSelected = true;
            format.SelectedIndex = previousFormat;
            endpoint.SelectedItem = previousEndpoint;
            surroundMode.SelectedIndex = previousSurroundMode;
            strength.Value = previousStrength;
            Volatile.Write(ref capture.FastProbe, false);
            Volatile.Write(ref capture.SurroundProbe, false);
            controller.SetFixedOutputDevice(previousOutput);
        }

        static bool SavedSurround(TheaterSurroundMode mode, float strength, TheaterDetectionMode? policy = null)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(profileDirectory!, "theater.json")));
                var saved = document.RootElement;
                return saved.TryGetProperty("SurroundMode", out var selectedMode) && selectedMode.GetInt32() == (int)mode &&
                    (policy is null || saved.GetProperty("DetectionMode").GetInt32() == (int)policy.Value) &&
                    saved.TryGetProperty("SurroundStrength", out var selectedStrength) &&
                    Math.Abs(selectedStrength.GetSingle() - strength) < .00001f;
            }
            catch (Exception ex) when (ex is IOException or JsonException) { return false; }
        }
    }

    private static async Task ValidateLiveChannelDialogAsync(MainWindow window, UnifiedOutputsViewModel outputs,
        UnifiedOutputRow row, PreviewLocalSink? monitor)
    {
        IEnumerable<T> Popups<T>() where T : DependencyObject => VisualTreeHelper.GetOpenPopupsForXamlRoot(window.RootElement.XamlRoot)
            .Where(p => p.Child is not null).SelectMany(p => Find<T>(p.Child));
        CheckBox? DefaultBox() => Popups<CheckBox>().FirstOrDefault(box => box.Content is string text && text.StartsWith("默认立体声"));
        CheckBox[] Channels(string name)
        {
            var picker = Popups<DropDownButton>().Single(button => button.Name == name);
            return ((StackPanel)((Flyout)picker.Flyout).Content).Children.OfType<CheckBox>().ToArray();
        }
        async Task<CheckBox> OpenAsync()
        {
            row.EditChannelsCommand.Execute(null);
            await Until(() => DefaultBox() is not null && Popups<Button>().Any(button => button.Name == "PrimaryButton"));
            return DefaultBox()!;
        }
        async Task CloseAsync(bool save)
        {
            var action = Popups<Button>().Single(button => save ? button.Name == "PrimaryButton" :
                button.Name == "CloseButton" || button.Content is "取消");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(action)).Invoke();
            await Until(() => DefaultBox() is null);
        }

        var useDefault = await OpenAsync();
        var left = Channels("LeftChannelPicker");
        var right = Channels("RightChannelPicker");
        useDefault.IsChecked = false;
        Check(left.Any(box => box.IsChecked == true) && right.Any(box => box.IsChecked == true),
            "从默认下混进入自定义分配时沿用已有声道，不会突然静音");
        foreach (var box in left) box.IsChecked = box.Content is "前左";
        foreach (var box in right) box.IsChecked = box.Content is "前右";
        if (monitor is not null)
        {
            // The synthetic front channels are exact opposites. Summing them on the left must
            // silence the actual mixed PCM before Save, without muting the input or the device.
            bool Near(float ratio) => Math.Abs(Volatile.Read(ref monitor.FrontOutputRatio) - ratio) < .0001f;
            var extra = left.Single(box => box.Content is "前右");
            extra.IsChecked = true;
            await Until(() => Near(0));
            Check(Volatile.Read(ref monitor.LastFrontRms) > .1f && row.ChannelSummary.Contains("默认立体声"),
                "勾选前右立即与前左反相抵消，原始输入仍有声，草稿未保存");
            extra.IsChecked = false;
            await Until(() => Near(1));
            extra.IsChecked = true;
            await Until(() => Near(0));
            useDefault.IsChecked = true;
            await Until(() => Near(1));
            useDefault.IsChecked = false;
            await Until(() => Near(0));
            Check(true, "逐次勾选、取消勾选和切换默认立体声都驱动真实混音器试听");
            foreach (var box in left.Concat(right)) box.IsChecked = false;
            Check(!Popups<Button>().Single(button => button.Name == "PrimaryButton").IsEnabled &&
                Popups<TextBlock>().Any(text => text.Name == "ChannelPreviewHint" && text.Text.Contains("临时静音")),
                "清空双侧只临时静音，禁用保存并提示还原方式");
            await CloseAsync(save: false);
            await Until(() => Near(1));
            Check(row.ChannelSummary.Contains("默认立体声"), "取消声道弹窗恢复原始下混和输出电平");
            return;
        }

        await CloseAsync(save: true);
        await Until(() => row.ChannelSummary.Contains("前左") && row.ChannelSummary.Contains("前右"));
        using var profile = JsonDocument.Parse(File.ReadAllText(Path.Combine(profileDirectory!, "theater.json")));
        var saved = profile.RootElement.GetProperty("Outputs").EnumerateArray()
            .Single(entry => entry.GetProperty("DeviceKey").GetString() == row.Key).GetProperty("Mix");
        Check(outputs.IsPlaying && !outputs.HasPendingMode && !saved.GetProperty("IsDownmix").GetBoolean() &&
            saved.GetProperty("Left").GetArrayLength() == 1 && saved.GetProperty("Right").GetArrayLength() == 1 &&
            saved.GetProperty("Left")[0].GetInt32() == (int)TheaterChannel.FrontLeft &&
            saved.GetProperty("Right")[0].GetInt32() == (int)TheaterChannel.FrontRight,
            "播放中保存组合自定义左右声道，写入影院配置，无需重新应用");
        var reset = await OpenAsync();
        Check(reset.IsChecked == false, "重开声道弹窗保留组合自定义分配");
        reset.IsChecked = true;
        await CloseAsync(save: true);
        await Until(() => row.ChannelSummary.Contains("默认立体声"));
    }

    private static async Task ValidateStandardGainAsync(MainWindow window, PreviewLocalSink monitor)
    {
        var volume = monitor.Volume;
        var delay = monitor.Delay;
        var settings = window.OpenSettings();
        await Until(() => settings.RootElement.IsLoaded);
        settings.SelectCategory("Playback");
        var toggle = (ToggleSwitch)settings.RootElement.FindName("StandardGainToggle");
        var slider = (Slider)settings.RootElement.FindName("StandardGainSlider");
        var reset = (Button)settings.RootElement.FindName("ResetStandardGain");
        Check(toggle.IsOn && slider.IsEnabled && slider.Minimum == -12 && slider.Maximum == 0 &&
            slider.StepFrequency == .5 && slider.Value == -4 && Near(-4),
            "普通投放默认补偿 −4 dB，范围 −12 到 0 dB，每档 0.5 dB");
        slider.Value = -7.5;
        await Until(() => Near(-7.5) && Saved(true, -7.5));
        toggle.IsOn = false;
        await Until(() => Near(0));
        Check(!slider.IsEnabled && slider.Value == -7.5, "关闭补偿恢复原声，保留手动值");
        toggle.IsOn = true;
        await Until(() => Near(-7.5));
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(reset)).Invoke();
        await Until(() => Near(-4) && slider.Value == -4 && Saved(true, -4));
        Check(!monitor.Disposed && !monitor.SampleGap && monitor.Volume == volume && monitor.Delay == delay,
            "播放中调节、关闭和恢复补偿，混音后的电平实时变化，音量和延迟保持不变");
        settings.Close();

        bool Near(double db) => Math.Abs(Volatile.Read(ref monitor.FrontOutputRatio) - Math.Pow(10, db / 20)) < .0001;
        static bool Saved(bool enabled, double db)
        {
            try
            {
                using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(profileDirectory!, "windows-standard-gain.json")));
                var root = file.RootElement;
                return root.GetProperty("Enabled").GetBoolean() == enabled && root.GetProperty("Decibels").GetDouble() == db;
            }
            catch (Exception ex) when (ex is IOException or JsonException) { return false; }
        }
    }

    private static async Task ValidateFixedModeActionsAsync(MainWindow window, UnifiedOutputsViewModel outputs, string report)
    {
        var selected = outputs.SelectedKeys.Order(StringComparer.Ordinal).ToArray();
        var sessions = Sessions.ToArray();
        var status = (TextBlock)window.RootElement.FindName("PlaybackStatus");
        var pendingHint = (TextBlock)window.RootElement.FindName("PendingModeHint");
        Check(status.Text.Length > 0 && pendingHint.Text.Length > 0 && status.Text != pendingHint.Text,
            "主窗口区域分别显示播放状态和一条待应用提示");
        await ValidateAsync(window.RootElement,
            (ScrollViewer)window.RootElement.FindName("UnifiedOutputs"),
            (FrameworkElement)window.RootElement.FindName("OutputsHeading"),
            (Button)window.RootElement.FindName("ApplyOutputsButton"),
            (FrameworkElement)window.RootElement.FindName("PendingModeHint"), "主窗口");
        await SaveImageAsync(window.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "pending-mode-main.png"));

        var quick = window.QuickControl;
        quick.ShowAt(1000, 800);
        await Until(() => quick.RootElement.IsLoaded);
        try
        {
            var quickStatus = (TextBlock)quick.RootElement.FindName("QuickPlaybackStatus");
            var quickHint = (TextBlock)quick.RootElement.FindName("QuickPendingModeHint");
            Check(quickStatus.Text == status.Text && quickHint.Text == pendingHint.Text && quickStatus.Text != quickHint.Text,
                "托盘浮窗只在固定操作区显示待应用提示");
            await ValidateAsync(quick.RootElement,
                (ScrollViewer)quick.RootElement.FindName("QuickOutputsScroll"),
                (FrameworkElement)quick.RootElement.FindName("QuickOutputActions"),
                (Button)quick.RootElement.FindName("QuickApplyOutputsButton"),
                (FrameworkElement)quick.RootElement.FindName("QuickPendingModeHint"), "托盘浮窗");
            await SaveImageAsync(quick.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "pending-mode-quick.png"));
            var picker = (UnifiedOutputsControl)quick.RootElement.FindName("SharedOutputPicker");
            var options = Find<ToggleButton>(picker).First(control => control.Name == "OutputOptions");
            var details = Find<FrameworkElement>(picker).Single(control => control.Name == "OutputDetails" &&
                ReferenceEquals(control.DataContext, options.DataContext));
            await ValidateOutputMotionAsync(picker, options, quick.RootElement, "托盘浮窗");
            var delay = Find<DelayEditor>(details).Single();
            ValidateCompactOutput(options, delay, quick.RootElement, "托盘浮窗");
            Check(FitsWidth(options, quick.RootElement) && FitsWidth(delay, quick.RootElement) &&
                FitsWidth((TextBox)delay.FindName("DelayInput"), quick.RootElement),
                "托盘窄窗的设备详情和精确延迟输入完整显示");
            await SaveImageAsync(quick.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "quick-expanded.png"));
            options.IsChecked = false;
        }
        finally { quick.AppWindow.Hide(); window.ShowAndActivate(); }
        Check(selected.SequenceEqual(outputs.SelectedKeys.Order(StringComparer.Ordinal)) &&
            Sessions.SequenceEqual(sessions) && sessions.All(session => !session.Disposed),
            "滚动主窗和浮窗检查待应用配置不改变设备选择，也不新增采集或音响会话");

        async Task ValidateAsync(FrameworkElement root, ScrollViewer scroll, FrameworkElement toolbar,
            Button apply, FrameworkElement hint, string surface)
        {
            var maximumHeight = scroll.MaxHeight;
            try
            {
                // Constrain only the device viewport so this exercises real
                // scrolling even on a large validation monitor.
                scroll.MaxHeight = 96;
                root.UpdateLayout();
                await Until(() => scroll.ScrollableHeight > 0 && apply.ActualWidth > 0);
                var picker = (FrameworkElement)root.FindName("SharedOutputPicker");
                var bar = Find<ScrollBar>(scroll).Single(control => control.Orientation == Orientation.Vertical && control.ActualWidth > 0);
                Check(Bounds(scroll, root).Right - Bounds(picker, root).Right >= 15 &&
                    Bounds(bar, root).Left + 1 >= Bounds(picker, root).Right,
                    $"{surface}滚动条位于设备列表的留白区，不覆盖设备操作");
                var fixedBounds = Bounds(apply, root);
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                await Until(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1);
                root.UpdateLayout();
                Check(apply.Visibility == Visibility.Visible && hint.Visibility == Visibility.Visible &&
                    apply.Command is { } command && ReferenceEquals(command, outputs.ApplyModeCommand) && command.CanExecute(null) &&
                    DescendsFrom(apply, toolbar) && DescendsFrom(hint, toolbar) &&
                    !DescendsFrom(apply, scroll) && !DescendsFrom(hint, scroll) && FullyVisible(apply, root) && FullyVisible(hint, root),
                    $"{surface}设备列表滚到底后，应用按钮和待应用提示仍在可见固定操作区");
                scroll.ChangeView(null, 0, null, disableAnimation: true);
                await Until(() => scroll.VerticalOffset < 1);
                root.UpdateLayout();
                Check(fixedBounds.Equals(Bounds(apply, root)) && FullyVisible(apply, root),
                    $"{surface}列表滚回顶部不丢失应用按钮，固定操作区位置不变");
            }
            finally { scroll.MaxHeight = maximumHeight; root.UpdateLayout(); }
        }

        static bool DescendsFrom(DependencyObject element, DependencyObject ancestor)
        {
            for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (ReferenceEquals(parent, ancestor)) return true;
            return false;
        }
        static bool FullyVisible(FrameworkElement element, FrameworkElement root)
        {
            var bounds = Bounds(element, root);
            return bounds.Width > 0 && bounds.Height > 0 && bounds.X >= -1 && bounds.Y >= -1 &&
                bounds.Right <= root.ActualWidth + 1 && bounds.Bottom <= root.ActualHeight + 1;
        }
    }

    private static global::Windows.Foundation.Rect Bounds(FrameworkElement element, FrameworkElement root) =>
        element.TransformToVisual(root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

    private static async Task ValidateOutputMotionAsync(UnifiedOutputsControl picker, ToggleButton options, FrameworkElement root, string surface)
    {
        var reveal = Find<OutputRevealPanel>(picker).Single(element => element.Name == "OutputReveal" &&
            ReferenceEquals(element.DataContext, options.DataContext));
        var next = Find<ToggleButton>(picker).First(button => button.Name == "OutputOptions" && !ReferenceEquals(button, options));
        var peer = (Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(options);
        var motionEnabled = new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        root.UpdateLayout();
        var nextCollapsed = Bounds(next, root).Top;
        var expanded = await TraceToggleAsync(true);
        var expandedHeight = reveal.ActualHeight;
        Check(reveal.Visibility == Visibility.Visible && expandedHeight > 32 && Bounds(next, root).Top > nextCollapsed + 32,
            $"{surface}展开设备详情会推开下一行并完整显示控件");
        var collapsed = await TraceToggleAsync(false);
        Check(reveal.Visibility == Visibility.Collapsed && Math.Abs(Bounds(next, root).Top - nextCollapsed) < 1,
            $"{surface}收起后释放详情占用的空间");
        if (motionEnabled)
        {
            Check(expanded.Any(IsInMotion) && collapsed.Any(IsInMotion), $"{surface}展开和收起均经过中间高度");
        }

        peer.Toggle();
        await Until(() => options.IsChecked == true);
        peer.Toggle();
        await Until(() => options.IsChecked == false);
        await TraceToggleAsync(true);
        Check(reveal.Visibility == Visibility.Visible && Math.Abs(reveal.ActualHeight - expandedHeight) < 1,
            $"{surface}快速反向切换后，详情停在最终展开状态");

        bool IsInMotion(double height) => height > 1 && height < expandedHeight - 1;

        async Task<List<double>> TraceToggleAsync(bool expandedState)
        {
            var samples = new List<double>();
            void RecordHeight(object? sender, object args) => samples.Add(reveal.ActualHeight);
            root.LayoutUpdated += RecordHeight;
            try
            {
                peer.Toggle();
                await Until(() => options.IsChecked == expandedState && !reveal.IsAnimating);
                root.UpdateLayout();
                return samples;
            }
            finally { root.LayoutUpdated -= RecordHeight; }
        }
    }

    private static void ValidateCompactOutput(ToggleButton options, DelayEditor delay, FrameworkElement root, string surface)
    {
        var details = (FrameworkElement)VisualTreeHelper.GetParent(delay);
        var label = Find<TextBlock>(details).Single(control => control.Name == "OutputVolumeLabel");
        var volume = Find<Slider>(details).Single(control => control.Name == "OutputVolume");
        var delayLabel = (TextBlock)delay.FindName("DelayLabel");
        var delaySlider = (Slider)delay.FindName("DelaySlider");
        var presenter = Find<ContentPresenter>(options).Single(control => control.Name == "ContentPresenter");
        Check(OnSameRow(label, volume) && OnSameRow(delayLabel, delaySlider) && Math.Abs(Bounds(label, root).X - Bounds(delayLabel, root).X) < 1,
            $"{surface}音量和延迟标签与各自滑条同一行，并沿左侧对齐");
        Check(options.IsChecked == true && options.Content is FontIcon { Glyph: "\uE70E" } &&
            presenter.Background is SolidColorBrush { Color.A: 0 } && ((TextBlock)delay.FindName("InputHint")).Visibility == Visibility.Collapsed,
            $"{surface}展开箭头保持无底色，延迟的重复说明不占行");

        bool OnSameRow(FrameworkElement first, FrameworkElement second)
        {
            var left = Bounds(first, root);
            var right = Bounds(second, root);
            return left.Width > 0 && right.Width > 0 && left.Right < right.Left &&
                Math.Abs(left.Y + left.Height * .5 - right.Y - right.Height * .5) <= 2;
        }
    }

    private static bool FitsWidth(FrameworkElement element, FrameworkElement root)
    {
        var bounds = Bounds(element, root);
        return bounds.Width > 0 && bounds.X >= -1 && bounds.Right <= root.ActualWidth + 1;
    }

    private static async Task ValidateDesktopParityAsync(MainWindow window, WindowsViewModel vm,
        DesktopController controller, string report)
    {
        var media = (NowPlayingCard)window.RootElement.FindName("MediaCard");
        var mediaDetails = (Expander)window.RootElement.FindName("MediaDetails");
        mediaDetails.IsExpanded = true;
        await Until(() => media.IsLoaded && media.ActualWidth > 0);
        Check(media.ViewModel?.Title == "示例歌曲" && media.ViewModel.HasMedia && !media.ViewModel.CanPlayPause,
            "媒体卡片使用合成数据，未提供播放器能力时禁用控制");
        window.ShowAndActivate();
        window.RootElement.UpdateLayout();
        var coverBox = (FrameworkElement)media.FindName("ArtworkBox");
        var progressBar = (Slider)media.FindName("ProgressSlider");
        var origin = new global::Windows.Foundation.Point(0, 0);
        Check(progressBar.TransformToVisual(media).TransformPoint(origin).Y >=
            coverBox.TransformToVisual(media).TransformPoint(origin).Y + coverBox.ActualHeight,
            "媒体进度位于封面下方，窄窗也不重叠");
        var settings = window.OpenSettings();
        await Until(() => settings.RootElement.IsLoaded);
        var navigation = (NavigationView)settings.RootElement.FindName("SettingsNavigation");
        Check(navigation.MenuItems.Count == 7, "独立设置提供七个分类入口");
        var theme = (ComboBox)settings.RootElement.FindName("ThemeChoice");
        var background = (ComboBox)settings.RootElement.FindName("BackgroundChoice");
        settings.SelectCategory("Appearance");
        theme.SelectedIndex = 1;
        background.SelectedIndex = 1;
        Check(window.RootElement.RequestedTheme == ElementTheme.Light && settings.RootElement.RequestedTheme == ElementTheme.Light,
            "外观偏好立即同步到主窗和设置，未改变音频设置");
        await Task.Delay(100);
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-appearance.png"));
        settings.SelectCategory("Artwork");
        var format = (ComboBox)settings.RootElement.FindName("ArtworkFormatChoice");
        var hdArtwork = (ToggleSwitch)settings.RootElement.FindName("AppleMusicHighResolutionToggle");
        Check(!hdArtwork.IsOn, "Apple Music 高清封面默认关闭，界面检查不请求真实播放器缓存或网络");
        hdArtwork.IsOn = true;
        Check(new MiPlay.Windows.Media.MediaPreferences(profileDirectory!).AppleMusicHighResolution,
            "Apple Music 高清封面开关独立保存");
        format.SelectedItem = "PNG";
        ((ComboBox)settings.RootElement.FindName("ArtworkDimensionChoice")).SelectedItem = 512;
        var saved = new MiPlay.Windows.Media.MediaPreferences(profileDirectory!);
        Check(saved.ArtworkFormat == "PNG" && saved.MaxDimension == 512 && saved.AvailableFormats.Contains("WebP"),
            "封面设置真实保存，随包 WebP 编码器可用");
        var qualityControl = (NumberBox)settings.RootElement.FindName("ArtworkQualityChoice");
        Check(!qualityControl.IsEnabled, "PNG 不显示可调整的编码质量");
        format.SelectedItem = "WebP";
        Check(qualityControl.IsEnabled && ((TextBlock)settings.RootElement.FindName("ArtworkFormatHint")).Text.Contains("实验"),
            "WebP 实验选项启用编码质量并说明接收端兼容性");
        var webpPreference = new MiPlay.Windows.Media.MediaPreferences(profileDirectory!);
        Check(webpPreference.ArtworkFormat == "WebP", "WebP 选择保存后可重新读取");
        Check(webpPreference.AppleMusicHighResolution && hdArtwork.IsOn,
            "切换封面格式不关闭 Apple Music 高清来源");
        await ValidateWebpPreviewAsync(media.ViewModel!);
        await Task.Delay(100);
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-webp.png"));
        format.SelectedItem = "PNG";
        await Task.Delay(100);
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-artwork.png"));
        settings.SelectCategory("Source");
        await vm.RefreshDirectOutputDevicesAsync();
        var output = (ComboBox)settings.RootElement.FindName("DirectOutputCombo");
        await Until(() => output.IsEnabled && vm.DirectOutputDevices.Any(o => o.Id == "test"));
        output.SelectedItem = vm.DirectOutputDevices.First(o => o.Id == "test");
        await Until(() => controller.Snapshot.FixedOutputDevice?.Id == "test");
        Check(controller.Snapshot.AudioSource is null, "固定输出选择已接入真实控件并保存为系统音源");
        for (var refresh = 0; refresh < 2; refresh++)
        {
            await vm.RefreshDirectOutputDevicesAsync();
            await Task.Delay(80);
            Check(output.SelectedItem is AudioSourceItem { Id: "test" } && controller.Snapshot.FixedOutputDevice?.Id == "test",
                "刷新普通播放设备后选中项和持久化设备均保留：" + (refresh + 1));
        }
        audio!.DefaultOutputPresent = false;
        await vm.RefreshDirectOutputDevicesAsync();
        await Task.Delay(80);
        Check(output.SelectedItem is AudioSourceItem { Id: "test", DisplayName: var missingOutput } && missingOutput.Contains("未连接") &&
            controller.Snapshot.FixedOutputDevice?.Id == "test", "普通设备断开仍保留已选ID，不自动改用默认输出");
        audio.DefaultOutputPresent = true;
        await vm.RefreshDirectOutputDevicesAsync();
        await Task.Delay(80);
        Check(output.SelectedItem is AudioSourceItem { Id: "test", DisplayName: "测试输出" }, "普通设备重连后恢复真实名称与选择");
        output.SelectedItem = vm.DirectOutputDevices.First(o => o.Id == "");
        await Until(() => controller.Snapshot.FixedOutputDevice is null);
        settings.SelectCategory("Playback");
        await Task.Delay(120);
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-standard-gain.png"));
        var localToggle = (ToggleSwitch)settings.RootElement.FindName("ShowLocalOutputsToggle");
        localToggle.IsOn = true;
        Check(window.Outputs!.ShowLocalOutputs, "设置中的电脑设备开关同步到统一列表");
        localToggle.IsOn = false;
        Check(!window.Outputs.ShowLocalOutputs, "关闭显示开关隐藏未选电脑输出");
        settings.SelectCategory("Routing");
        Check(Find<Button>((FrameworkElement)settings.RootElement.FindName("RoutingPage")).Any(button => button.Content is "打开影院声道设置"),
            "声道设置引导回统一设备列表，不再有普通与影院两套分配");
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-routing.png"));
        await ValidateQqLyricsControlsAsync(settings, media.ViewModel!, report);
        settings.Close();
        var reopened = window.OpenSettings();
        await Until(() => reopened.RootElement.IsLoaded);
        Check(((ComboBox)reopened.RootElement.FindName("ThemeChoice")).SelectedIndex == 1 &&
            ((ComboBox)reopened.RootElement.FindName("BackgroundChoice")).SelectedIndex == 1 &&
            (string?)((ComboBox)reopened.RootElement.FindName("ArtworkFormatChoice")).SelectedItem == "PNG" &&
            ((ToggleSwitch)reopened.RootElement.FindName("AppleMusicHighResolutionToggle")).IsOn,
            "关闭重开设置保留主题、背景和封面参数");
        reopened.SelectCategory("Appearance");
        ((ComboBox)reopened.RootElement.FindName("ThemeChoice")).SelectedIndex = 2;
        Check(window.RootElement.RequestedTheme == ElementTheme.Dark, "深色选择立即应用到已打开主窗口");
        var quick = window.QuickControl;
        quick.ShowAt(1000, 800);
        await Until(() => quick.RootElement.IsLoaded);
        quick.RootElement.UpdateLayout();
        Check(ReferenceEquals(((NowPlayingCard)quick.RootElement.FindName("MediaCard")).ViewModel, media.ViewModel) &&
            quick.RootElement.RequestedTheme == ElementTheme.Dark, "托盘浮窗复用媒体和设备状态，并采用相同主题");
        await Task.Delay(250);
        await SaveImageAsync(quick.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "quick-controls.png"));
        quick.AppWindow.Hide();
        ((ComboBox)reopened.RootElement.FindName("ThemeChoice")).SelectedIndex = 0;
        ((ComboBox)reopened.RootElement.FindName("BackgroundChoice")).SelectedIndex = 0;
        ((ToggleSwitch)reopened.RootElement.FindName("AppleMusicHighResolutionToggle")).IsOn = false;
        reopened.Close();
        window.ShowAndActivate();
        await Task.Delay(350);
        window.RootElement.UpdateLayout();
        mediaDetails.IsExpanded = false;
        await Task.Delay(250);
        window.RootElement.UpdateLayout();
        await SaveImageAsync(window.RootElement, Path.ChangeExtension(report, ".png"));
    }

    private static async Task ValidateQqLyricsControlsAsync(SettingsWindow settings, MiPlay.Windows.Media.NowPlayingViewModel model, string report)
    {
        settings.SelectCategory("Media");
        var enabled = (ToggleSwitch)settings.RootElement.FindName("QqLyricsEnabledToggle");
        var fuzzy = (ToggleSwitch)settings.RootElement.FindName("QqAllowFuzzyLyricsToggle");
        var nativeId = (ToggleSwitch)settings.RootElement.FindName("QqReadCurrentSongIdToggle");
        var online = (ToggleSwitch)settings.RootElement.FindName("QqOnlineLyricsSearchToggle");
        Check(!enabled.IsOn && !fuzzy.IsOn, "QQ 歌词实验默认关闭，模糊匹配默认关闭，开启歌词后自动严格查找");
        Check(!nativeId.IsOn && online.IsOn, "QQ 进程只读识别默认关闭，启用歌词后允许 QQ 同源候选搜索");
        Check(settings.RootElement.FindName("QqStrictLocalLyricsToggle") is null &&
            fuzzy.OffContent.ToString()!.Contains("自动查找"), "已移除自动本地查找的独立关闭选项");
        enabled.IsOn = true;
        fuzzy.IsOn = true;
        nativeId.IsOn = true;
        online.IsOn = false;
        var saved = new MiPlay.Windows.Media.MediaPreferences(profileDirectory!);
        Check(saved.QqLyricsEnabled && saved.QqAllowFuzzyLyrics && saved.AppleMusicHighResolution,
            "QQ 歌词与模糊匹配开关分别保存，不覆盖 Apple Music 封面设置");
        Check(saved.QqReadCurrentSongId && !saved.QqOnlineLyricsSearch, "只读识别和在线候选搜索分别保存");
        nativeId.IsOn = false;
        online.IsOn = true;
        var previous = model.Snapshot;
        model.Apply(new(new("QQMusic.exe", "合成歌曲", "合成歌手", "合成专辑", 120), "QQ 音乐", 10, true,
            Lyrics: "[00:00.00]synthetic", LyricsStatus: "已读取 1 行 · 模糊匹配（实验）", LyricsSource: "QQ 本地缓存", LyricsConfidence: "FuzzyLocal"));
        await Task.Delay(80);
        var status = (TextBlock)settings.RootElement.FindName("QqLyricsStatus");
        var associate = (Button)settings.RootElement.FindName("QqAssociateSong");
        Check(status.Text.Contains("模糊匹配") && model.HasLyrics && associate.IsEnabled,
            "真实设置窗口明确显示模糊歌词状态，QQ 来源提供关联入口");
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-qq-lyrics.png"));
        var choices = new MiPlay.Windows.Media.Lyrics.QqLyricsCandidate[]
        {
            new(new("123456", "001AbCd123EfGh", "合成歌曲", "合成歌手", "原版专辑", 120), 92, "歌名、歌手一致；专辑不同", false),
            new(new("123457", "001AbCd123EfGi", "合成歌曲", "合成歌手", "合成专辑", 121), 100, "歌名、歌手、专辑和时长一致", true)
        };
        var withCandidates = model.Snapshot with { CommandToken = "synthetic-candidate-binding", LyricsCandidates = choices,
            LyricsIdentityStatus = "合成只读状态；未访问真实 QQ 进程" };
        model.Apply(withCandidates);
        var candidatePanel = (ContentControl)settings.RootElement.FindName("QqCandidatePanel");
        ((Expander)candidatePanel.Content).IsExpanded = true;
        var candidateChoice = (ComboBox)settings.RootElement.FindName("QqLyricsCandidateChoice");
        await Task.Delay(80);
        Check(candidateChoice.Items.Count == 2, "候选列表呈现版本、时长与匹配依据");
        candidateChoice.SelectedIndex = 0;
        var chosen = candidateChoice.SelectedItem;
        var once = (Button)settings.RootElement.FindName("QqUseCandidateOnce");
        var remember = (Button)settings.RootElement.FindName("QqRememberCandidate");
        Check(once.IsEnabled && remember.IsEnabled, "选择候选后提供本次使用和使用并记住");
        model.Apply(withCandidates with { Position = 11 });
        await Task.Delay(50);
        Check(ReferenceEquals(candidateChoice.SelectedItem, chosen), "普通进度刷新不重置已选歌词候选");
        await Task.Delay(160);
        candidatePanel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.1 });
        await Task.Delay(100);
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-qq-candidates.png"));
        fuzzy.IsOn = false;
        Check(!new MiPlay.Windows.Media.MediaPreferences(profileDirectory!).QqAllowFuzzyLyrics,
            "关闭模糊匹配立即保存，自动查找继续使用默认严格匹配");
        model.Apply(previous);
        await Task.Delay(50);
        Check(!associate.IsEnabled && !model.HasLyrics, "切到其他播放器后禁用 QQ 关联并清除显示的歌词状态");
        Check(candidateChoice.Items.Count == 0 && !once.IsEnabled && !remember.IsEnabled,
            "切歌或来源变化撤回旧候选和操作入口");
        enabled.IsOn = false;
        Check(!new MiPlay.Windows.Media.MediaPreferences(profileDirectory!).QqLyricsEnabled,
            "关闭歌词实验开关立即保存，原生界面验证不请求真实缓存或 QQ 网络接口");
    }

    private static async Task ValidateWebpPreviewAsync(MiPlay.Windows.Media.NowPlayingViewModel model)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var pixels = new byte[320 * 160 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 40; pixels[i + 1] = (byte)(i / 4 % 320 * 255 / 319);
            pixels[i + 2] = 190; pixels[i + 3] = 255;
        }
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, 320, 160, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        var source = new byte[(int)stream.Size];
        using (var reader = stream.AsStreamForRead()) await reader.ReadExactlyAsync(source);
        var encoded = await MiPlay.Windows.Media.WindowsArtworkEncoder.EncodeAsync(source,
            new("WebP", 512, 256 * 1024, 90, false), CancellationToken.None);
        Check(encoded is not null && System.Text.Encoding.ASCII.GetString(encoded.Bytes, 8, 4) == "WEBP",
            "原生界面包实际编码出 WebP 数据");
        MiPlay.Windows.Media.MediaPresentation WithArtwork(byte[]? bytes) => new(
            new("preview", "示例歌曲", "示例歌手", "示例专辑", 240), "播放器预览", 80, true,
            Artwork: bytes, ArtworkSummary: encoded!.Summary);
        model.Apply(WithArtwork(encoded!.Bytes));
        model.Apply(WithArtwork(null));
        await Task.Delay(100);
        Check(model.Artwork is null && model.ArtworkBytes is null, "清除封面后迟到的 WebP 预览不会恢复旧图");
        model.Apply(WithArtwork(encoded.Bytes));
        await Until(() => model.Artwork is not null && model.ArtworkBytes is { Length: > 8 });
        Check(model.ArtworkBytes![0] == 137 && model.ArtworkBytes[1] == 80 &&
            System.Text.Encoding.ASCII.GetString(encoded.Bytes, 8, 4) == "WEBP",
            "WebP 通过独立 PNG 预览显示，投送字节保留 WebP");
    }

    private static string SettingsScreenshot(string report) => Path.Combine(Path.GetDirectoryName(report)!,
        Path.GetFileNameWithoutExtension(report) + "-settings.png");

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Checks.Add(message);
        Console.WriteLine(message);
    }
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint handle, uint message, nint wParam, nint lParam);
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }
    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var descendant in Find<T>(child)) yield return descendant;
        }
    }
    private static async Task SaveImageAsync(FrameworkElement root, string path)
    {
        var bitmap = new RenderTargetBitmap();
        // RenderTargetBitmap omits the OS compositor's Mica surface. Supply
        // the themed fallback while capturing so translucent controls are not
        // exported as almost-white pixels on a transparent PNG.
        var fill = root.FindName("OpaqueBackground") as FrameworkElement;
        var previous = fill?.Visibility;
        if (fill is not null) fill.Visibility = Visibility.Visible;
        try { await bitmap.RenderAsync(root); }
        finally { if (fill is not null && previous is { } visibility) fill.Visibility = visibility; }
        var buffer = await bitmap.GetPixelsAsync();
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }
    private sealed class PreviewDiscovery : ISpeakerDiscovery
    {
        public bool SingleOnline = true;
        public string SingleName = "书房音箱";
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken token)
        {
            var uri = new Uri("http://192.0.2.1:8899/");
            var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
            Speaker Make(string id, string name, SpeakerIdentity? identity = null) => new(id, name, "模拟设备",
                new(id, name, "Xiaomi", "", IPAddress.Parse(id == "left" ? "192.0.2.1" : id == "right" ? "192.0.2.2" : "192.0.2.3"), uri, endpoint, endpoint, endpoint, ""), identity);
            return Task.FromResult<IReadOnlyList<Speaker>>([
                Make("left", "客厅左", new("客厅左", "Art", "stereo", "客厅立体声", "left", true)),
                Make("right", "客厅右", new("客厅右", "Art", "stereo", "客厅立体声", "right", false)),
                ..(SingleOnline ? new[] { Make("single", SingleName) } : [])]);
        }
    }
    private sealed class SyntheticTheaterCapture
    {
        internal int OpenCalls;
        internal int Blocks;
        internal bool SurroundProbe;
        internal bool FastProbe;
        internal string? EndpointId;
        internal TheaterAudioBlock? FirstBlock;

        internal async IAsyncEnumerable<TheaterAudioBlock> ReadSceneAsync(string endpoint, TheaterPlaybackScene scene,
            Action<MiPlay.Platform.Windows.TheaterCaptureReading> notify, bool redirectedPlayback,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            MiPlay.Platform.Windows.TheaterCaptureReading? pending = null;
            await foreach (var block in ReadAsync(endpoint, 0, reading => pending = reading, MiPlay.Platform.Windows.TheaterCaptureMode.EndpointFormat,
                token, TheaterSurroundMode.Original, redirectedPlayback).ConfigureAwait(false))
            {
                var rendered = scene.Process(block);
                if (pending is { } reading)
                {
                    pending = null;
                    notify(reading with
                    {
                        Peaks = PeakLevels(block),
                        BusPeaks = PeakLevels(rendered),
                        AmbienceTarget = rendered.AmbienceTarget
                    });
                }
                yield return rendered;
            }

            static float[] PeakLevels(TheaterAudioBlock block)
            {
                var peaks = new float[block.Channels.Count];
                for (var i = 0; i < block.InterleavedSamples.Length; i++)
                {
                    var channel = i % peaks.Length;
                    peaks[channel] = Math.Max(peaks[channel], Math.Abs(block.InterleavedSamples[i]));
                }
                return peaks;
            }
        }

        internal async IAsyncEnumerable<TheaterAudioBlock> ReadAsync(string endpoint, float strength,
            Action<MiPlay.Platform.Windows.TheaterCaptureReading>? notify, MiPlay.Platform.Windows.TheaterCaptureMode mode,
            [EnumeratorCancellation] CancellationToken token, TheaterSurroundMode surround, bool redirectedPlayback)
        {
            EndpointId = endpoint;
            Interlocked.Increment(ref OpenCalls);
            var layout = TheaterAudioBlock.Surround71Layout;
            var peaks = Enumerable.Range(1, 8).Select(channel => .01f * channel).ToArray();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            long sample = 0;
            var count = 0;
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var frames = Volatile.Read(ref FastProbe) ? 19_200 : 960;
                var pcm = new float[frames * layout.Count];
                if (Volatile.Read(ref SurroundProbe))
                {
                    // A stereo signal padded to 7.1 lets the test separate native and generated levels.
                    for (var frame = 0; frame < frames; frame++)
                    {
                        var tone = .2f * MathF.Sin(2 * MathF.PI * 1_000 * ((sample + frame) % 48_000) / 48_000);
                        pcm[frame * layout.Count] = tone;
                        pcm[frame * layout.Count + 1] = -tone;
                    }
                }
                else
                    for (var frame = 0; frame < frames; frame++) peaks.CopyTo(pcm, frame * layout.Count);
                var block = new TheaterAudioBlock(sample, layout, pcm);
                FirstBlock ??= block;
                sample += block.FrameCount;
                Interlocked.Increment(ref Blocks);
                if (count++ % 10 == 0)
                    notify?.Invoke(new(48_000, 32, 0x63F, layout, peaks, 6, 0, 0)
                    {
                        BusPeaks = peaks,
                        SourceChannelMask = 0,
                        LayoutAssumed = true,
                        IsLoopback = true,
                        InputDiscontinuityFlags = 1,
                        DroppedCaptureBlocks = 2,
                        CaptureReopenAttempts = 3,
                    });
                yield return block;
            }
        }
    }

    private sealed class NoAudioPlatform : IDesktopAudioPlatform
    {
        public int CaptureCalls;
        public int SyntheticCaptureCalls;
        public bool SimulateApplication;
        public SyntheticAppCapture? ApplicationCapture;
        public bool DefaultOutputPresent = true, VirtualOutputPresent = true;
        public string VirtualOutputName = "模拟虚拟声卡";
        public bool SupportsLocalMute => true;
        public bool SupportsVirtualAudioRoute => true;
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => new("test", "测试输出");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() =>
            [..(DefaultOutputPresent ? new[] { GetDefaultOutputDevice() } : []),
             ..(VirtualOutputPresent ? new[] { new AudioSourceItem("virtual-test", VirtualOutputName) } : [])];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [new("42", "模拟播放器", 42)];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection)
        {
            if (SimulateApplication)
            {
                SyntheticCaptureCalls++;
                return ApplicationCapture = new SyntheticAppCapture(selection);
            }
            CaptureCalls++;
            throw new InvalidOperationException("UI validation must never capture audio.");
        }
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }
    private sealed class SyntheticAppCapture(CaptureSelection selection) : IAudioCaptureSource
    {
        internal volatile bool Running;
        public bool IsRunning => Running;
        public CaptureSelection Selection => selection;
        public CaptureHealth Health => new(DateTimeOffset.UtcNow, null, null, 1);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            Running = true;
            var frame = new byte[destination.FrameByteCount];
            frame[1] = 64;
            destination.Write(frame);
            return Task.CompletedTask;
        }
        public Task StopAsync() { Running = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Running = false; return ValueTask.CompletedTask; }
    }

    private sealed class PreviewLocalSink(MiPlay.Platform.Windows.WindowsTheaterLocalOutputSettings settings)
        : MiPlay.Platform.Windows.IWindowsTheaterLocalOutput
    {
        public int Blocks;
        public long LastSample;
        public bool Disposed;
        public bool SampleGap;
        public float LastCinemaWeight;
        public float FrontOutputRatio;
        public float LastRearRms, LastFrontRms;
        public TheaterAudioBlock? FirstBlock;
        public int Volume = settings.Volume, Delay = settings.DelayMilliseconds;
        private long nextSample;
        private TheaterStereoMixer? mixer;
        private TheaterChannel[] layout = [];
        public void Push(TheaterAudioBlock block)
        {
            if (FirstBlock is not null && nextSample != block.FirstSample) SampleGap = true;
            FirstBlock ??= block;
            nextSample = block.FirstSample + block.FrameCount;
            Volatile.Write(ref LastSample, block.FirstSample);
            Volatile.Write(ref LastCinemaWeight, block.ModeBlend?.GetCinemaWeight(block.FrameCount - 1) ?? 0);
            Volatile.Write(ref LastRearRms, ChannelRms(TheaterChannel.BackLeft));
            var frontRms = ChannelRms(TheaterChannel.FrontLeft);
            Volatile.Write(ref LastFrontRms, frontRms);
            // With only the front pair active the default downmix has unity gain before compensation.
            if (frontRms > 0)
            {
                if (mixer is null || !layout.SequenceEqual(block.Channels))
                {
                    layout = block.Channels.ToArray();
                    mixer = new TheaterStereoMixer(settings.Mix, layout);
                }
                double power = 0;
                for (var frame = 0; frame < block.FrameCount; frame++)
                {
                    mixer.Mix(block, frame, out var left, out _);
                    power += left * left;
                }
                Volatile.Write(ref FrontOutputRatio, (float)Math.Sqrt(power / block.FrameCount) / frontRms);
            }
            Interlocked.Increment(ref Blocks);

            float ChannelRms(TheaterChannel channel)
            {
                var index = -1;
                for (var i = 0; i < block.Channels.Count; i++)
                    if (block.Channels[i] == channel) { index = i; break; }
                if (index < 0 || block.FrameCount == 0) return 0;
                double squares = 0;
                for (var frame = 0; frame < block.FrameCount; frame++)
                {
                    var offset = frame * block.Channels.Count + index;
                    var value = block.InterleavedSamples[offset];
                    if (block.ModeBlend is { CinemaSamples: { } cinema } blend)
                        value += (cinema[offset] - value) * blend.GetCinemaWeight(frame);
                    squares += value * value;
                }
                return (float)Math.Sqrt(squares / block.FrameCount);
            }
        }
        public void SetDelay(int value) => Delay = value;
        public void SetVolume(int value) => Volume = value;
        public void Dispose() => Disposed = true;
    }

    private sealed class PreviewEncoderFactory : IAacEncoderFactory
    {
        public IAacEncoder Start(string executablePath, int bitRate)
        {
            Interlocked.Increment(ref theaterEncoderStarts);
            return new PreviewEncoder();
        }
    }
    private sealed class PreviewEncoder : IAacEncoder
    {
        private readonly System.Threading.Channels.Channel<byte[]> output = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        public ValueTask WritePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
            => output.Writer.WriteAsync(pcm[..4].ToArray(), cancellationToken);
        public async ValueTask<byte[]?> ReadAccessUnitAsync(CancellationToken cancellationToken)
            => await output.Reader.ReadAsync(cancellationToken);
        public ValueTask CompleteInputAsync(CancellationToken cancellationToken) => DisposeAsync();
        public ValueTask DisposeAsync() { output.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class PreviewSession : ICastSession
    {
        public int VolumeCalls;
        public bool Disposed;
        public int Delay;
        public MiPlaySystemAudioRequest? Request;
        public int? ReceiverVolume { get; private set; } = 25;
        public MiPlayCastDiagnostics Diagnostics { get; private set; } = new(MiPlayCastState.Idle, "");
        public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged;
        public Task StartAsync(MiPlaySystemAudioRequest request, CancellationToken token)
        {
            Request = request;
            Diagnostics = new(MiPlayCastState.Streaming, "模拟投放",
                AccessUnits: 50, BufferedAccessUnits: 3,
                CaptureDiscontinuities: 2, CaptureBuffer: new(20, 0, 1),
                ReceiverReportedLatencyMilliseconds: 480, ReceiverReportAgeMilliseconds: 15);
            DiagnosticsChanged?.Invoke(this, Diagnostics);
            return Task.CompletedTask;
        }
        public Task StopAsync() => Task.CompletedTask;
        public Task SetVolumeAsync(int volume, CancellationToken token) { Interlocked.Increment(ref VolumeCalls); ReceiverVolume = volume; return Task.CompletedTask; }
        public Task SetDelayAsync(int milliseconds, CancellationToken token) { Delay = milliseconds; return Task.CompletedTask; }
        public Task SetCaptureAsync(CaptureSelection selection, CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
