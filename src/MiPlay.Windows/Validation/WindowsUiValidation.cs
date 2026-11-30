using System.Net;
using System.Runtime.InteropServices;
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
using global::Windows.Graphics.Imaging;
using global::Windows.Storage;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Validation;

/// <summary>Explicit opt-in native UI regression: synthetic devices, no sockets or audio capture.</summary>
internal static class WindowsUiValidation
{
    private static readonly List<PreviewSession> Sessions = [];
    private static readonly List<string> Checks = [];
    private static NoAudioPlatform? audio;
    private static string? profileDirectory;

    internal static DesktopController CreateController(out IDesktopAudioPlatform platform, out DesktopStore store)
    {
        var directory = Path.Combine(Path.GetDirectoryName(Program.ValidationReport!)!, "profiles", Guid.NewGuid().ToString("N"));
        profileDirectory = directory;
        platform = audio = new NoAudioPlatform();
        store = new DesktopStore(directory);
        return new DesktopController(platform, new PreviewDiscovery(), store,
            () => { var session = new PreviewSession(); Sessions.Add(session); return session; }, () => "synthetic-test-encoder",
            theaterEncoderFactory: new PreviewEncoderFactory());
    }

    internal static async Task RunAsync(MainWindow window, WindowsViewModel vm, DesktopController controller,
        string report, Func<Task> exit)
    {
        string? failure = null;
        try
        {
            await controller.RefreshAsync();
            await Until(() => vm.Items.Count == 2);
            await Until(() => window.RootElement.IsLoaded && window.RootElement.ActualWidth > 0);
            window.RootElement.UpdateLayout();
            var cinemaAction = (Button)window.RootElement.FindName("TheaterToggle");
            var modes = (SelectorBar)window.RootElement.FindName("ModeSelector");
            var shared = new[] { "PlaybackHeader", "MediaCard", "SharedInput", "AudioSourceCombo", "ModeSelector" }
                .Select(name => (FrameworkElement)window.RootElement.FindName(name)).ToArray();
            global::Windows.Foundation.Rect[] SharedBounds()
            {
                window.RootElement.UpdateLayout();
                return shared.Select(element => element.TransformToVisual(window.RootElement).TransformBounds(
                    new global::Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight))).ToArray();
            }
            var idleBounds = SharedBounds();
            var ordinaryOutputs = (ScrollViewer)window.RootElement.FindName("OrdinaryOutputs");
            var cinemaPane = (ScrollViewer)window.RootElement.FindName("CinemaPane");
            Check(modes.SelectedItem == modes.Items[0] && ordinaryOutputs.Visibility == Visibility.Visible &&
                cinemaPane.Visibility == Visibility.Collapsed && !Find<Button>(ordinaryOutputs).Contains(cinemaAction),
                "普通模式的播放目标只列音响，影院属于独立模式");
            modes.SelectedItem = modes.Items[1];
            Check(idleBounds.All(bounds => bounds.Height > 0) && idleBounds.SequenceEqual(SharedBounds()) &&
                shared.All(element => element.Visibility == Visibility.Visible), "空闲切换模式时标题、媒体、输入和模式栏的位置与尺寸完全相同");
            Check(cinemaPane.Visibility == Visibility.Visible && ordinaryOutputs.Visibility == Visibility.Collapsed &&
                cinemaAction.Content is "布置影院" && !controller.Snapshot.TheaterActive && Sessions.Count == 0,
                "空布局可从影院模式开始布置，选择模式不会启动投放");
            modes.SelectedItem = modes.Items[0];
            Check(vm.Items.Count(i => i.IsGroup) == 1, "原生组合合并为一行，单台音箱单独显示");
            Check(!controller.Snapshot.Speakers.Any(c => c.Selected), "启动不自动投放");
            await Until(() => Find<Button>(window.RootElement).Any(b => b.Name == "SpeakerToggle" && b.DataContext is SpeakerItemViewModel { IsGroup: true }));
            var button = Find<Button>(window.RootElement).First(b => b.Name == "SpeakerToggle" && b.DataContext is SpeakerItemViewModel { IsGroup: true });
            Check(button.Command is not null && button.Command.CanExecute(null), "真实 WinUI 按钮绑定可用");
            button.Command!.Execute(null);
            await Until(() => controller.Snapshot.Speakers.Count(c => c.Selected) == 2 && Sessions.Count == 2);
            await Until(() => vm.Items.First(i => i.IsGroup).HasControls);
            window.RootElement.UpdateLayout();
            var liveBounds = SharedBounds();
            Check(Sessions.All(s => s.Request is not null), "选择组合启动两个模拟会话");
            modes.SelectedItem = modes.Items[1];
            Check(liveBounds.SequenceEqual(SharedBounds()), "投放时浏览另一模式保持公共区域位置");
            Check(controller.Snapshot.Speakers.Count(c => c.Selected) == 2 && !controller.Snapshot.TheaterActive &&
                !Sessions.Any(s => s.Disposed), "在普通投放中查看影院，保留原会话");
            modes.SelectedItem = modes.Items[0];
            var source = (ComboBox)window.RootElement.FindName("AudioSourceCombo");
            Check(!source.IsEnabled && Sessions.All(s => s.Request?.Selection is CaptureSelection.SystemMix),
                "默认投放系统声音，投放期间锁定音频来源");
            var volume = Find<Slider>(window.RootElement).First(s => s.Name == "VolumeSlider" && s.DataContext is SpeakerItemViewModel { IsGroup: true });
            volume.Value = 41;
            await Until(() => controller.Snapshot.Speakers.Where(c => c.GroupId == "stereo").All(c => c.Volume == 41));
            Check(Sessions.All(s => s.ReceiverVolume == 41), "真实音量滑块双向绑定并联动组合");
            var expander = Find<Expander>(window.RootElement).First(e => e.DataContext is SpeakerItemViewModel { IsGroup: true });
            expander.IsExpanded = true;
            window.RootElement.UpdateLayout();
            await Task.Delay(120);
            var delay = Find<Slider>(window.RootElement).First(s => s.Name == "DelaySlider" && s.DataContext is SpeakerItemViewModel { IsGroup: true });
            delay.Value = 500;
            await Until(() => controller.Snapshot.Speakers.Where(c => c.GroupId == "stereo").All(c => c.DelayMilliseconds == 500));
            await Until(() => Sessions.All(s => s.Delay == 500));
            Check(Sessions.Count == 2 && Sessions.All(s => !s.Disposed), "延迟热更新保留原会话");
            await SaveImageAsync(window.RootElement, Path.ChangeExtension(report, ".png"));
            var settings = window.OpenSettings();
            await Until(() => settings.RootElement.IsLoaded && settings.RootElement.ActualWidth > 0);
            settings.RootElement.UpdateLayout();
            Check(window.RootElement.FindName("AudioQualityCombo") is null && settings.AppWindow.Id != window.AppWindow.Id,
                "投放设置位于独立原生窗口，主面板不混入设置表单");
            var diagnostics = (TextBlock)settings.RootElement.FindName("LiveAudioDiagnostics");
            Check(diagnostics.Text.Contains("断帧 2") && diagnostics.Text.Contains("排队 3 帧") &&
                diagnostics.Text.Contains("接收端回报 480 ms"), "实时诊断分别显示采集、发送和接收反馈");
            var quality = (ComboBox)settings.RootElement.FindName("AudioQualityCombo");
            quality.SelectedIndex = 1;
            await Until(() => controller.Snapshot.AudioBitRate == 320000 && !controller.Snapshot.Speakers.Any(c => c.Selected));
            await Until(() => !vm.Items.Any(i => i.Selected));
            Check(Sessions.All(s => s.Disposed), "音质控件切换停止旧会话");
            var synchronized = (ToggleSwitch)settings.RootElement.FindName("SyncToggle");
            synchronized.IsOn = false;
            await Until(() => !controller.Snapshot.SynchronizedPlayback);
            Check(!vm.SynchronizedPlayback, "同步开关双向绑定");
            var mute = (ToggleSwitch)settings.RootElement.FindName("MuteToggle");
            mute.IsOn = true;
            await Until(() => controller.Snapshot.MuteLocalOutput);
            Check(mute.IsEnabled && vm.MuteLocalOutput, "独立设置中的仅音箱播放开关同步到控制器");
            await SaveImageAsync(settings.RootElement, SettingsScreenshot(report));
            var settingsClosed = false;
            settings.Closed += (_, _) => settingsClosed = true;
            settings.Close();
            await Until(() => settingsClosed);
            var reopenedSettings = window.OpenSettings();
            await Until(() => reopenedSettings.RootElement.IsLoaded);
            Check(!ReferenceEquals(settings, reopenedSettings) && vm.AudioQualityIndex == 1 && vm.MuteLocalOutput,
                "关闭及重开设置保留已保存选项，主窗口继续运行");
            window.ShowAndActivate();
            source.IsDropDownOpen = true;
            await Until(() => source.Items.Count == 2);
            source.IsDropDownOpen = false;
            source.SelectedIndex = 1;
            await Until(() => controller.Snapshot.AudioSource?.ProcessId == 42);
            modes.SelectedItem = modes.Items[1];
            await Until(() => ((TextBlock)window.RootElement.FindName("TheaterSource")).Text.Contains("模拟播放器"));
            Check(source.SelectedItem is AudioSourceItem { ProcessId: 42 } && SharedBounds()[3].Height > 0,
                "影院直接使用同一个应用选择控件和已选播放器");
            modes.SelectedItem = modes.Items[0];
            Check(!((ToggleSwitch)reopenedSettings.RootElement.FindName("MuteToggle")).IsEnabled && vm.MuteLocalOutput,
                "下拉列表刷新音频会话，单应用投放保留但不应用系统静音设置");
            reopenedSettings.Close();
            var single = Find<Button>(window.RootElement).First(b => b.Name == "SpeakerToggle" && b.DataContext is SpeakerItemViewModel { IsGroup: false });
            single.Command!.Execute(null);
            await Until(() => controller.Snapshot.Speakers.Any(c => c.Id == "single" && c.Selected) && Sessions.Count == 3);
            Check(Sessions.Last().Request!.AudioBitRate == 320000, "新会话使用已保存音质");
            Check(Sessions.Last().Request?.Selection is CaptureSelection.Process { ProcessId: 42, IncludeChildren: true },
                "应用选项启动对应进程树的投放");
            await Until(() => vm.StopCommand.CanExecute(null));
            var stop = (Button)window.RootElement.FindName("StopAllButton");
            stop.Command!.Execute(null);
            await Until(() => !controller.Snapshot.Speakers.Any(c => c.Selected));
            await Until(() => !vm.Items.Any(i => i.Selected));
            Check(Sessions.All(s => s.Disposed), "全部停止释放模拟会话");
            await Until(() => source.IsEnabled);
            source.SelectedIndex = 0;
            await Until(() => controller.Snapshot.AudioSource is null);
            Check(vm.CanMuteLocalOutput && vm.MuteLocalOutput, "切回系统声音恢复原静音设置");
            var routeSettings = window.OpenSettings();
            await Until(() => routeSettings.RootElement.IsLoaded);
            var routeMode = (ComboBox)routeSettings.RootElement.FindName("AudioRouteModeCombo");
            routeMode.SelectedIndex = 1;
            await Until(() => vm.VirtualRouteEndpoints.Count == 2);
            Check(controller.Snapshot.AudioRoute.Mode == DesktopAudioRouteMode.Direct,
                "切换选项草稿不会改变已保存的采集方式");
            var virtualEndpoint = (ComboBox)routeSettings.RootElement.FindName("VirtualAudioRouteEndpointCombo");
            virtualEndpoint.SelectedItem = vm.VirtualRouteEndpoints.Single(device => device.Id == "virtual-test");
            var monitorEndpoint = (ComboBox)routeSettings.RootElement.FindName("MonitorAudioRouteEndpointCombo");
            monitorEndpoint.SelectedItem = vm.MonitorRouteEndpoints.Single(device => device.Id == "test");
            await vm.RefreshAudioRouteEndpointsAsync();
            await Task.Delay(80);
            Check(virtualEndpoint.SelectedItem is AudioSourceItem { Id: "virtual-test" } &&
                monitorEndpoint.SelectedItem is AudioSourceItem { Id: "test" } &&
                controller.Snapshot.AudioRoute.Mode == DesktopAudioRouteMode.Direct,
                "刷新保留虚拟设备和电脑监听草稿，控件不变空且不提前保存");
            audio!.VirtualOutputPresent = false;
            await vm.RefreshAudioRouteEndpointsAsync();
            await Task.Delay(80);
            Check(virtualEndpoint.SelectedItem is AudioSourceItem { Id: "virtual-test", DisplayName: var missingName } &&
                missingName.Contains("未连接"), "设备暂时断开后仍显示已选虚拟端点，不丢失草稿");
            audio.VirtualOutputPresent = true;
            audio.VirtualOutputName = "模拟虚拟声卡（更名）";
            await vm.RefreshAudioRouteEndpointsAsync();
            await Task.Delay(80);
            Check(virtualEndpoint.SelectedItem is AudioSourceItem { Id: "virtual-test", DisplayName: "模拟虚拟声卡（更名）" } &&
                monitorEndpoint.SelectedItem is AudioSourceItem { Id: "test" }, "虚拟设备重连和改名后按ID恢复，电脑监听保持选择");
            var saveRoute = (Button)routeSettings.RootElement.FindName("SaveAudioRouteButton");
            await Until(() => saveRoute.Command.CanExecute(null));
            saveRoute.Command.Execute(null);
            await Until(() => controller.Snapshot.AudioRoute is { Mode: DesktopAudioRouteMode.Virtual, VirtualEndpointId: "virtual-test" });
            await Until(() => !source.IsEnabled);
            Check(vm.CanMuteLocalOutput, "虚拟声卡模式待机时可设置本机监听");
            single.Command.Execute(null);
            await Until(() => Sessions.Count == 4 && Sessions.Last().Request is not null);
            Check(Sessions.Last().Request?.Selection is CaptureSelection.VirtualSystemMix { EndpointId: "virtual-test" },
                "虚拟模式投放固定到所选端点");
            await Until(() => !routeMode.IsEnabled && !vm.CanMuteLocalOutput);
            await Until(() => vm.StopCommand.CanExecute(null));
            stop.Command!.Execute(null);
            await Until(() => routeMode.IsEnabled);
            routeMode.SelectedIndex = 0;
            await Until(() => saveRoute.Command.CanExecute(null));
            saveRoute.Command.Execute(null);
            await Until(() => controller.Snapshot.AudioRoute.Mode == DesktopAudioRouteMode.Direct && source.IsEnabled);
            Check(controller.Snapshot.AudioRoute.VirtualEndpointId == "virtual-test",
                "切回直接采集后保留虚拟设备选项");
            routeSettings.Close();
            var theater = window.OpenTheater() ?? throw new InvalidOperationException("无法打开家庭影院窗口");
            await Until(() => theater.RootElement.IsLoaded && theater.RootElement.ActualWidth > 0);
            var theaterFormat = (ComboBox)theater.RootElement.FindName("CaptureFormat");
            var theaterOutputs = (StackPanel)theater.RootElement.FindName("SpeakerRows");
            var layout = (TheaterSpeakerLayoutView)((ContentControl)theater.RootElement.FindName("LayoutHost")).Content;
            var input = (TextBlock)theater.RootElement.FindName("InputSummary");
            var startTheater = (Button)theater.RootElement.FindName("Start");
            theater.RootElement.UpdateLayout();
            Check(theater.AppWindow.Id != window.AppWindow.Id && theaterFormat.Items.Count == 4 && theaterOutputs.Children.Count == 0 &&
                input.Text == "请选择音源" && !startTheater.IsEnabled, "首页显示尚未选择的音源和真实空状态");
            await ValidateSurroundSettingsAsync(theater, controller);
            var markerNames = new[] { "FrontLeft", "FrontCenter", "FrontRight", "LowFrequency", "SideLeft", "SideRight", "BackLeft", "BackRight" };
            string MarkerTooltip(string name) => ((TextBlock)ToolTipService.GetToolTip((Button)layout.FindName(name))).Text;
            Check(markerNames.All(name => layout.FindName(name) is Button { IsTabStop: true }) &&
                markerNames.All(name => MarkerTooltip(name).Contains("未分配")), "7.1 八个标准声道可用键盘访问并说明未分配状态");
            var pairChoice = theater.NetworkOutputChoices.Single(choice => choice.StereoPair);
            Check(pairChoice.SpeakerIds.SequenceEqual(new[] { "left", "right" }) &&
                theater.AddNetworkOutput(pairChoice.Key!, rear: false) && !theater.AddNetworkOutput(pairChoice.Key!, rear: true) &&
                theaterOutputs.Children.Count == 1, "音响列表直接按角色添加，一个立体声组合占一行且不会重复加入");
            Check(MarkerTooltip("FrontLeft").Contains("客厅立体声") && MarkerTooltip("FrontLeft").Contains("左侧音响") &&
                MarkerTooltip("FrontRight").Contains("右侧音响"), "摆位图显示立体声组和实际输出侧");
            theater.RootElement.UpdateLayout();
            var rowSettings = Find<ToggleButton>(theaterOutputs).Single(button => button.Content is "自定义");
            rowSettings.IsChecked = true;
            theater.RootElement.UpdateLayout();
            var channelPickers = Find<DropDownButton>(theaterOutputs).ToArray();
            static CheckBox[] ChannelBoxes(DropDownButton picker) =>
                ((StackPanel)((Flyout)picker.Flyout).Content).Children.OfType<CheckBox>().ToArray();
            var leftBoxes = ChannelBoxes(channelPickers[0]);
            var rightBoxes = ChannelBoxes(channelPickers[1]);
            leftBoxes.Single(box => (string)box.Content == "后左").IsChecked = true;
            Check(leftBoxes.Length == 8 && rightBoxes.Length == 8 && leftBoxes.Count(box => box.IsChecked == true) == 3 &&
                rightBoxes.Single(box => (string)box.Content == "后左").IsChecked == false &&
                MarkerTooltip("BackLeft").Contains("客厅立体声") && MarkerTooltip("BackLeft").Contains("左侧音响"),
                "编辑左侧声道即时更新摆位图，不改变右侧配置");
            rowSettings.IsChecked = false;
            var backLeft = (Button)layout.FindName("BackLeft");
            var routeFlyout = (Flyout)backLeft.Flyout;
            theater.RootElement.UpdateLayout();
            await Until(() => backLeft.IsLoaded && backLeft.ActualWidth > 0);
            routeFlyout.ShowAt(backLeft);
            await Until(() => routeFlyout.IsOpen && routeFlyout.Content is FrameworkElement { IsLoaded: true });
            Check(Find<TextBlock>((FrameworkElement)routeFlyout.Content).Any(label => label.Text.Contains("客厅左")),
                "声道弹窗显示立体声组合中实际分配的音响名称");
            routeFlyout.Hide();
            var localSpeaker = (ToggleSwitch)theater.RootElement.FindName("LocalEnabled");
            var localOutputs = (StackPanel)theater.RootElement.FindName("LocalRows");
            var calibration = (Button)theater.RootElement.FindName("Calibration");
            Check(!localSpeaker.IsOn && localOutputs.Visibility == Visibility.Collapsed, "电脑直连音响默认关闭");
            localSpeaker.IsOn = true;
            await Until(() => localOutputs.Visibility == Visibility.Visible);
            Check(localOutputs.Children.Count == 1 && calibration.IsEnabled, "电脑音响拥有独立输出行，选择音响后可打开校准");
            localSpeaker.IsOn = false;
            var syncWindow = window.OpenSynchronization()!;
            await Until(() => syncWindow.RootElement.IsLoaded);
            Check(syncWindow.ReferenceSelector.Items.Count == 2 && syncWindow.TargetSelector.Items.Count == 2,
                "通用音响同步独立枚举设备并将立体声组合保留为一个输出");
            Check(Find<Button>(syncWindow.RootElement).Any(b => b.Content is "播放测试音") &&
                Find<Button>(syncWindow.RootElement).Count(b => b.Content is string label && (label.StartsWith("提前 ") || label.StartsWith("延后 "))) == 6,
                "同步工具提供两组选择、辨认和三级微调");
            var syncBuffer = syncWindow.BufferEditor;
            syncBuffer.Value = 1200;
            Check(controller.Synchronization.BufferMilliseconds == 1000 && syncWindow.Draft.BufferMilliseconds == 1200,
                "调整仅修改草稿，不立即覆盖全局设置");
            await syncWindow.CloseAsync();
            syncWindow = window.OpenSynchronization()!;
            await Until(() => syncWindow.RootElement.IsLoaded);
            Check(syncWindow.Draft.BufferMilliseconds == 1000, "取消并重开丢弃未保存调整");
            syncBuffer = syncWindow.BufferEditor;
            syncBuffer.Value = 1100;
            var saveSync = Find<Button>(syncWindow.RootElement).Single(b => b.Content is "保存");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(saveSync)).Invoke();
            await Until(() => controller.Synchronization.BufferMilliseconds == 1100);
            Check(new DesktopStore(profileDirectory).Load().Synchronization.BufferMilliseconds == 1100,
                "保存校准通过实际按钮持久化至全局配置");
            await SaveImageAsync(syncWindow.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "output-synchronization.png"));
            await syncWindow.CloseAsync();
            controller.SaveSynchronization(new());
            syncWindow = window.OpenSynchronization()!;
            await Until(() => syncWindow.RootElement.IsLoaded);
            void InvokeSync(string label)
            {
                var control = Find<Button>(syncWindow.RootElement).Single(b => b.Content is string text && text == label);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(control)).Invoke();
            }
            var sessionCount = Sessions.Count;
            await controller.StopAllAsync();
            InvokeSync("播放测试音");
            await Until(() => Find<Button>(syncWindow.RootElement).Single(b => b.Content is "两台一起").IsEnabled ||
                Find<InfoBar>(syncWindow.RootElement).Any(bar => bar.IsOpen));
            Check(!Find<InfoBar>(syncWindow.RootElement).Any(bar => bar.IsOpen), "校准启动成功：" +
                string.Join("; ", Find<InfoBar>(syncWindow.RootElement).Where(bar => bar.IsOpen).Select(bar => bar.Message)));
            var calibrationSessions = Sessions.Skip(sessionCount).ToArray();
            Check(calibrationSessions.Length == 3 && calibrationSessions.All(s => s.Request?.SharedAudioSession is not null),
                "校准使用三台模拟接收端的共享时间轴，立体声组合不拆开配置");
            InvokeSync("延后 10 ms");
            await Until(() => Find<Button>(syncWindow.RootElement).Single(b => b.Content is "两台一起").IsEnabled);
            Check(calibrationSessions.Any(s => s.Delay == 1010) && calibrationSessions.All(s => !s.Disposed) && Sessions.Count == sessionCount + 3,
                "调整延迟热更新原连接，不重建音响会话");
            InvokeSync("仅基准");
            await Until(() => Find<Button>(syncWindow.RootElement).Single(b => b.Content is "两台一起").IsEnabled);
            Check(Sessions.Count == sessionCount + 3 && calibrationSessions.All(s => !s.Disposed), "辨认参考保留两组连接");
            InvokeSync("保存");
            await Until(() => !controller.Snapshot.TheaterActive && controller.Synchronization.Corrections?.Count == 3);
            Check(calibrationSessions.All(s => s.Disposed) && controller.Snapshot.SynchronizedPlayback,
                "保存释放全部校准连接并为普通投放启用共享同步");
            await syncWindow.CloseAsync();
            controller.SaveSynchronization(new());
            var pulse = new OutputSynchronizationSignal();
            Check(pulse.Block(0).InterleavedSamples.All(v => v == 0), "校准信号在接收端就绪前保持静音");
            pulse.Select(1);
            var referencePulse = pulse.Block(0).InterleavedSamples;
            pulse.Select(2);
            var targetPulse = pulse.Block(0).InterleavedSamples;
            Check(referencePulse.Where((v, i) => i % 2 == 0).SequenceEqual(targetPulse.Where((v, i) => i % 2 == 1)) &&
                referencePulse.Where((v, i) => i % 2 == 1).All(v => v == 0) && referencePulse.Any(v => v != 0),
                "参考与目标使用完全相同节拍，独听时另一组为零信号");
            pulse.Select(3);
            var bothPulse = pulse.Block(0).InterleavedSamples;
            Check(bothPulse.Where((v, i) => i % 2 == 0).SequenceEqual(bothPulse.Where((v, i) => i % 2 == 1)),
                "同时对比共享逐样本时间轴");
            await ValidateAuditionSignalAsync();
            var inputEndpoint = (ComboBox)theater.RootElement.FindName("Endpoint");
            var endpointChoices = inputEndpoint.ItemsSource;
            inputEndpoint.ItemsSource = new[] { new MiPlay.Platform.Windows.TheaterCaptureEndpoint("preview-test", "模拟录音端") };
            inputEndpoint.SelectedIndex = 0;
            var detecting = theater.DetectInputAsync(token => Task.Delay(Timeout.InfiniteTimeSpan, token));
            try
            {
                var addOutput = (Button)theater.RootElement.FindName("AddOutput");
                var refreshOutputs = (Button)theater.RootElement.FindName("Refresh");
                var meter = (Button)theater.RootElement.FindName("Meter");
                var stopTheater = (Button)theater.RootElement.FindName("Stop");
                var auditionButton = Find<Button>(theaterOutputs).Single(button => button.Content is "试听");
                Check(!detecting.IsCompleted && !inputEndpoint.IsEnabled && !theaterFormat.IsEnabled &&
                    addOutput.IsEnabled && refreshOutputs.IsEnabled && localSpeaker.IsEnabled && calibration.IsEnabled &&
                    startTheater.IsEnabled && stopTheater.IsEnabled && auditionButton.IsEnabled,
                    "输入检测仅锁定采集端和格式，音响配置、试听、校准及开始投放继续可用");
                leftBoxes.Single(box => (string)box.Content == "侧左").IsChecked = true;
                Check(channelPickers.All(picker => picker.IsEnabled) && MarkerTooltip("SideLeft").Contains("客厅左"),
                    "检测时编辑声道即时更新摆位图");
                var calibrationPeer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(calibration);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)calibrationPeer).Invoke();
                await Until(() => detecting.IsCompleted && meter.Content is "检测输入");
                syncWindow = window.OpenSynchronization()!;
                await Until(() => syncWindow.RootElement.IsLoaded);
                Check(inputEndpoint.IsEnabled && theaterFormat.IsEnabled, "从影院打开通用同步会先释放输入检测");
                await syncWindow.CloseAsync();
                await Until(() => calibration.IsEnabled);
                await ValidateCinemaModeAsync(window, theater, vm, controller, pairChoice.Key!, cinemaAction);
            }
            finally
            {
                await theater.StopInputDetectionAsync();
                await detecting;
                inputEndpoint.ItemsSource = endpointChoices;
            }
            using (controller.BeginTheaterPlayback())
                Check(vm.StopCommand.CanExecute(null) && !source.IsEnabled, "家庭影院运行时可全部停止并锁定普通采集");
            await Until(() => source.IsEnabled);
            await SaveImageAsync(theater.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "home-theater.png"));
            await ValidateDesktopParityAsync(window, vm, controller, report);
            window.ShowAndActivate();
            Check(audio!.CaptureCalls == 0 && !vm.HasError, "全程未采集音频且无界面错误");
            PostMessage(WindowNative.GetWindowHandle(window), 0x0010, 0, 0);
            await Until(() => !window.AppWindow.IsVisible);
            Check(true, "关闭窗口隐藏到原生通知区，进程保持运行");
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
                captureCalls = audio?.CaptureCalls, syntheticSessions = Sessions.Count,
                screenshot = Path.ChangeExtension(report, ".png"), settingsScreenshot = SettingsScreenshot(report)
            }, new JsonSerializerOptions { WriteIndented = true }));
            await exit();
        }
    }

    private static async Task ValidateDesktopParityAsync(MainWindow window, WindowsViewModel vm,
        DesktopController controller, string report)
    {
        var media = (NowPlayingCard)window.RootElement.FindName("MediaCard");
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
        settings.SelectCategory("Routing");
        settings.RootElement.UpdateLayout();
        var options = (ItemsControl)settings.RootElement.FindName("ChannelRouteOptions");
        await Until(() => Find<ComboBox>(options).Any());
        Check(options.Items.Count == 1, "普通声道列表只包含独立音箱，不覆盖官方立体声组合");
        var route = Find<ComboBox>(options).First();
        route.SelectedIndex = 1;
        await Until(() => controller.Snapshot.Speakers.Single(s => s.Id == "single").ChannelRoute == DLNACast.Core.Audio.AudioChannelRoute.LeftAsMono);
        route.SelectedIndex = 0;
        await Until(() => controller.Snapshot.Speakers.Single(s => s.Id == "single").ChannelRoute == DLNACast.Core.Audio.AudioChannelRoute.Stereo);
        Check(true, "普通左右路由控件连接控制器，选择可恢复");
        await SaveImageAsync(settings.RootElement, Path.Combine(Path.GetDirectoryName(report)!, "settings-routing.png"));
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
        await SaveImageAsync(window.RootElement, Path.ChangeExtension(report, ".png"));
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

    private static async Task ValidateSurroundSettingsAsync(TheaterWindow theater, DesktopController controller)
    {
        var mode = (ComboBox)theater.RootElement.FindName("Mode");
        var strength = (Slider)theater.RootElement.FindName("Strength");
        string[] modeNames = ["自动（对 7.1 不处理）", "原始声源（不处理）", "仅处理立体声", "均处理"];
        Check(mode.Items.OfType<ComboBoxItem>().Select(item => item.Content as string).SequenceEqual(modeNames) &&
            mode.SelectedIndex == (int)TheaterSurroundMode.Automatic && strength.IsEnabled,
            "声道处理显示四档，新配置默认自动");
        mode.SelectedIndex = (int)TheaterSurroundMode.Original;
        Check(!strength.IsEnabled, "原始声源禁用环绕强度");
        strength.Value = 65;
        var save = (Button)theater.RootElement.FindName("Save");
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(save)).Invoke();
        var path = Path.Combine(profileDirectory!, "theater.json");
        await Until(() => File.Exists(path));
        var reopened = new TheaterWindow(controller, profileDirectory!, audio!);
        try
        {
            Check(((ComboBox)reopened.RootElement.FindName("Mode")).SelectedIndex == (int)TheaterSurroundMode.Original &&
                Math.Abs(((Slider)reopened.RootElement.FindName("Strength")).Value - 65) < 0.01,
                "保存后重新打开仍保留处理模式和环绕强度");
        }
        finally { await reopened.CloseAsync(); }

        await File.WriteAllTextAsync(path, "{\"SurroundStrength\":0.55}");
        var legacy = new TheaterWindow(controller, profileDirectory!, audio!);
        try
        {
            Check(((ComboBox)legacy.RootElement.FindName("Mode")).SelectedIndex == (int)TheaterSurroundMode.All &&
                Math.Abs(((Slider)legacy.RootElement.FindName("Strength")).Value - 55) < 0.01,
                "旧版补充后方环境声迁移为均处理");
        }
        finally { await legacy.CloseAsync(); }
        mode.SelectedIndex = (int)TheaterSurroundMode.StereoOnly;
        Check(strength.IsEnabled, "仅处理立体声时可调环绕强度");
        mode.SelectedIndex = (int)TheaterSurroundMode.Automatic;
        strength.Value = 50;
        theater.ShowAndActivate();
    }

    private static async Task ValidateCinemaModeAsync(MainWindow window, TheaterWindow theater, WindowsViewModel vm,
        DesktopController controller, string pairKey, Button card)
    {
        static void Click(Button b) => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(b)).Invoke();
        var save = (Button)theater.RootElement.FindName("Save");
        var revert = (Button)theater.RootElement.FindName("Revert");
        var endpoint = (ComboBox)theater.RootElement.FindName("Endpoint");
        var format = (ComboBox)theater.RootElement.FindName("CaptureFormat");
        format.SelectedIndex = 3;
        Check(((Slider)theater.RootElement.FindName("Strength")).Visibility == Visibility.Collapsed,
            "独占 7.1 配合自动时隐藏无效强度");
        var layout = (TheaterSpeakerLayoutView)((ContentControl)theater.RootElement.FindName("LayoutHost")).Content;
        var marker = (Button)layout.FindName("BackLeft");
        var flyout = (Flyout)marker.Flyout;
        flyout.ShowAt(marker);
        await Until(() => flyout.Content is FrameworkElement { IsLoaded: true });
        Click(Find<Button>((FrameworkElement)flyout.Content).Single(b => b.Content is "分配音响"));
        var dialogRoot = theater.RootElement.XamlRoot;
        IEnumerable<T> InPopups<T>() where T : DependencyObject => VisualTreeHelper.GetOpenPopupsForXamlRoot(dialogRoot)
            .Where(p => p.Child is not null).SelectMany(p => Find<T>(p.Child));
        await Until(() => InPopups<ComboBox>().Any(c => c.Header is "输出到"));
        var picker = InPopups<ComboBox>().Single(c => c.Header is "输出到");
        Check(picker.SelectedItem is ComboBoxItem { Content: string label } && label.Contains("客厅立体声"),
            "在摆位图点分配音响打开编辑器，默认选择已分配的物理组合");
        InPopups<CheckBox>().Single(box => box.Content is string name && name.Contains("同时添加")).IsChecked = true;
        Click(InPopups<Button>().Single(b => b.Name == "PrimaryButton"));
        string Details(string name) => ((TextBlock)ToolTipService.GetToolTip((Button)layout.FindName(name))).Text;
        await Until(() => Details("BackRight").Contains("客厅右"));
        Check(Details("BackRight").Contains("客厅右") && Details("FrontLeft").Contains("客厅左"),
            "从摆位分配可成对添加，同时保留已有前置声道");
        Click(save);
        await Until(() => !theater.HasDraft);
        theater.AssignChannel(pairKey, false, TheaterChannel.BackLeft, false, false, false);
        Check(theater.HasDraft && Details("BackLeft").Contains("未分配"), "取消单侧分配只改草稿");
        Click(revert);
        await Until(() => !theater.HasDraft);
        Check(Details("BackLeft").Contains("客厅左"), "撤销恢复已应用的左右路由");
        // The synthetic recording endpoint is intentionally absent from Windows after refreshing the editor.
        endpoint.ItemsSource = new[] { new MiPlay.Platform.Windows.TheaterCaptureEndpoint("preview-test", "模拟录音端") };
        endpoint.SelectedIndex = 0;
        Action<MiPlay.Platform.Windows.TheaterCaptureReading>? publishReading = null;
        theater.ReadSource = (_, _, notify, _, token, _) =>
        {
            publishReading = notify;
            return new TheaterAuditionSignal().ReadAsync(token);
        };
        theater.AppWindow.Hide();
        window.ShowAndActivate();
        var modes = (SelectorBar)window.RootElement.FindName("ModeSelector");
        modes.SelectedItem = modes.Items[1];
        var outputs = (ItemsControl)window.RootElement.FindName("TheaterOutputs");
        controller.SaveSynchronization(new(1000, new() { ["speaker:left"] = -20, ["speaker:right"] = 15 }));
        window.RootElement.UpdateLayout();
        var timing = Find<NumberBox>(outputs).Single(box => box.Name == "CinemaDelay" && box.DataContext is CinemaOutputRow { Name: "客厅立体声" });
        await Until(() => timing.Value == 980);
        Check(outputs.Items.OfType<CinemaOutputRow>().Any(r => r.Name == "客厅立体声" && r.Roles.Contains("环绕")),
            "影院模式单独列出已布置的音响及其角色");
        Click(card);
        var notice = (TextBlock)window.RootElement.FindName("TheaterNotice");
        await Until(() => theater.Casting && publishReading is not null && card.IsEnabled);
        var playing = Sessions.Where(session => !session.Disposed).ToArray();
        timing.Value = 1090;
        await Until(() => playing.Any(session => session.Delay == 1090) && playing.Any(session => session.Delay == 1125));
        Check(playing.All(session => !session.Disposed) && theater.Casting &&
            outputs.Items.OfType<CinemaOutputRow>().Any(row => row.PairTiming.Contains("右 1125 ms")),
            "影院列表实时调整已连接组合，保留左右 35 ms 校准差且无需重连");
        using (var persisted = JsonDocument.Parse(File.ReadAllText(Path.Combine(profileDirectory!, "theater.json"))))
            Check(persisted.RootElement.GetProperty("Outputs").EnumerateArray().Any(item =>
                item.GetProperty("DeviceKey").GetString() == pairKey && item.GetProperty("DelayTrim").GetInt32() == 110),
                "列表微调按设备保存");
        var channels = TheaterAudioBlock.Surround71Layout;
        var peaks = new float[channels.Count];
        peaks[(int)TheaterChannel.LowFrequency] = .25f;
        publishReading!(new(48000, 16, 0x63f, channels, peaks, 0, 0, 0) { BusPeaks = peaks });
        await Until(() => notice.Text.Contains("有信号但未分配"));
        Check(!theater.AppWindow.IsVisible && card.Content is "停止影院" && Details("LowFrequency").Contains("有信号") &&
            vm.Items.First(i => i.IsGroup).StateText == "家庭影院使用中", "主界面一键启动影院并显示活动设备与未分配的实测声道");
        dialogRoot = window.RootElement.XamlRoot;
        var sessionCount = Sessions.Count;
        modes.SelectedItem = modes.Items[0];
        Check(theater.Casting && Sessions.Count == sessionCount &&
            ((FrameworkElement)window.RootElement.FindName("OrdinaryOutputs")).Visibility == Visibility.Visible,
            "影院投放中切回普通页面仍保持整组播放");
        vm.Items.First(i => i.IsGroup).ToggleCommand.Execute(null);
        await Until(() => InPopups<Button>().Any(b => b.Name == "CloseButton" && b.Content is "取消"));
        Click(InPopups<Button>().Single(b => b.Name == "CloseButton" && b.Content is "取消"));
        await Until(() => card.IsEnabled);
        Check(theater.Casting && modes.SelectedItem == modes.Items[0], "取消单独投放保留影院会话及正在浏览的页面");
        modes.SelectedItem = modes.Items[1];

        // Exercise the real tray panel command while the dialog's owner is hidden.
        // A direct call on the visible main window cannot catch an invisible confirmation.
        window.AppWindow.Hide();
        var quick = window.QuickControl;
        quick.ShowAt(1000, 800);
        await Until(() => quick.AppWindow.IsVisible && quick.RootElement.IsLoaded);
        quick.RootElement.UpdateLayout();
        var quickSpeaker = Find<Button>(quick.RootElement).Single(button =>
            button.DataContext is SpeakerItemViewModel { IsGroup: true } item &&
            ReferenceEquals(button.Command, item.ToggleCommand));
        Check(!window.AppWindow.IsVisible && quickSpeaker.IsEnabled && quickSpeaker.Content is "切换为单独投放",
            "主窗口隐藏时，托盘快捷控制仍提供影院切换入口");
        var sessionsBeforeTraySwitch = Sessions.Count;
        Click(quickSpeaker);
        await Until(() => window.AppWindow.IsVisible &&
            InPopups<Button>().Any(button => button.Name == "CloseButton" && button.Content is "取消"));
        Check(window.AppWindow.IsVisible, "托盘切换影院先恢复主窗口，使确认框可见");
        Click(InPopups<Button>().Single(button => button.Name == "CloseButton" && button.Content is "取消"));
        await Until(() => card.IsEnabled && !vm.IsWorking &&
            !InPopups<Button>().Any(button => button.Name == "CloseButton" && button.Content is "取消"));
        Check(theater.Casting && !vm.Items.Any(item => item.Selected) && Sessions.Count == sessionsBeforeTraySwitch,
            "托盘取消切换可完成，保留原影院且不创建普通投放会话");
        quick.AppWindow.Hide();

        window.RootElement.UpdateLayout();
        await SaveImageAsync(window.RootElement, Path.Combine(Path.GetDirectoryName(Program.ValidationReport!)!, "cinema-mode.png"));
        Click(card);
        await Until(() => !theater.Casting && card.IsEnabled && !notice.Text.Contains("有信号但未分配"));
        Check(card.Content is "开始投放" && !Details("LowFrequency").Contains("分配前有信号") &&
            modes.SelectedItem == modes.Items[1], "停止影院后保留影院页面并清除实时信号提示");
        var sharedSource = (ComboBox)window.RootElement.FindName("AudioSourceCombo");
        await Until(() => sharedSource.IsEnabled);
        await vm.RefreshAudioSourcesAsync();
        sharedSource.SelectedItem = vm.AudioSources.Single(item => item.ProcessId == 42);
        endpoint.SelectedIndex = -1;
        await Until(() => theater.CanStart && theater.SourceSummary.Contains("模拟播放器"));
        audio!.SimulateApplication = true;
        try
        {
            using var inputTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using (var samples = MiPlay.Platform.Windows.WindowsTheaterApplicationCapture.ReadAsync(
                audio, vm.SelectedAudioSource, 0, TheaterSurroundMode.Original, _ => { }, inputTimeout.Token).GetAsyncEnumerator())
            {
                Check(await samples.MoveNextAsync() && samples.Current.FrameCount == PcmFrameFormat.MiPlayAac.SamplesPerFrame &&
                    samples.Current.Channels.SequenceEqual(TheaterAudioBlock.Surround71Layout) &&
                    samples.Current.InterleavedSamples[0] == .5f && samples.Current.InterleavedSamples.Skip(1).All(v => v == 0),
                    "应用左声道标记按 48 kHz 进入影院前左，其余七路保持静音");
            }
            var meter = (Button)theater.RootElement.FindName("Meter");
            Click(meter);
            await Until(() => audio.ApplicationCapture?.Running == true);
            Check(audio.ApplicationCapture?.Selection is CaptureSelection.Process { ProcessId: 42 } &&
                !format.IsEnabled && endpoint.SelectedItem is null, "影院检测从选定应用读取立体声，无需配置录音端点");
            Click(meter);
            await Until(() => audio.ApplicationCapture?.Running == false && meter.Content is "检测输入");
            Click(card);
            await Until(() => theater.Casting && card.IsEnabled);
            Check(theater.SourceSummary.Contains("模拟播放器") && Sessions.Any(session => !session.Disposed),
                "同一应用输入可启动影院音响组");
            Click(card);
            await Until(() => !theater.Casting && sharedSource.IsEnabled);
        }
        finally { audio.SimulateApplication = false; }
        sharedSource.SelectedIndex = 0;
        await Until(() => controller.Snapshot.AudioSource is null);
        modes.SelectedItem = modes.Items[0];
        theater.ShowAndActivate();
    }


    private static async Task ValidateAuditionSignalAsync()
    {
        var signal = new TheaterAuditionSignal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var samples = signal.ReadAsync(timeout.Token).GetAsyncEnumerator();
        Check(await samples.MoveNextAsync() && samples.Current.InterleavedSamples.All(sample => sample == 0),
            "试听在连接阶段保持静音");
        signal.SelectSide(right: false);
        var left = await samples.MoveNextAsync() && samples.Current.InterleavedSamples.Chunk(2).Any(frame => frame[0] != 0) &&
            samples.Current.InterleavedSamples.Chunk(2).All(frame => frame[1] == 0);
        signal.SelectSide(right: true);
        var right = await samples.MoveNextAsync() && samples.Current.InterleavedSamples.Chunk(2).Any(frame => frame[1] != 0) &&
            samples.Current.InterleavedSamples.Chunk(2).All(frame => frame[0] == 0);
        Check(left && right, "一次试听依次发出隔离的左右测试音");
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
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken token)
        {
            var uri = new Uri("http://192.0.2.1:8899/");
            var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
            Speaker Make(string id, string name, SpeakerIdentity? identity = null) => new(id, name, "模拟设备",
                new(id, name, "Xiaomi", "", IPAddress.Parse(id == "left" ? "192.0.2.1" : id == "right" ? "192.0.2.2" : "192.0.2.3"), uri, endpoint, endpoint, endpoint, ""), identity);
            return Task.FromResult<IReadOnlyList<Speaker>>([
                Make("left", "客厅左", new("客厅左", "Art", "stereo", "客厅立体声", "left", true)),
                Make("right", "客厅右", new("客厅右", "Art", "stereo", "客厅立体声", "right", false)),
                Make("single", "书房音箱")]);
        }
    }
    private sealed class NoAudioPlatform : IDesktopAudioPlatform
    {
        public int CaptureCalls;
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
            if (SimulateApplication && selection is CaptureSelection.Process { ProcessId: 42 })
                return ApplicationCapture = new SyntheticAppCapture(selection);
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

    private sealed class PreviewEncoderFactory : IAacEncoderFactory
    {
        public IAacEncoder Start(string executablePath, int bitRate) => new PreviewEncoder();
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
        public Task SetVolumeAsync(int volume, CancellationToken token) { ReceiverVolume = volume; return Task.CompletedTask; }
        public Task SetDelayAsync(int milliseconds, CancellationToken token) { Delay = milliseconds; return Task.CompletedTask; }
        public Task SetCaptureAsync(CaptureSelection selection, CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
