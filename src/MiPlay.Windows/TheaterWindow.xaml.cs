using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MiPlay.Core.Audio;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;
using global::Windows.Graphics;
using WinRT.Interop;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow : Window
{
    private static readonly (TheaterSpeakerRole Role, string Name)[] Roles =
    [
        (TheaterSpeakerRole.FrontLeft, "前置左"), (TheaterSpeakerRole.FrontRight, "前置右"),
        (TheaterSpeakerRole.FrontCenter, "中置"), (TheaterSpeakerRole.SurroundMono, "单只环绕"),
        (TheaterSpeakerRole.SurroundLeft, "左环绕"), (TheaterSpeakerRole.SurroundRight, "右环绕"),
        (TheaterSpeakerRole.LowFrequency, "低音炮")
    ];
    private readonly DesktopController controller;
    private readonly TheaterCastGroup group;
    private readonly string profilePath;
    private readonly List<SpeakerRow> rows = [];
    private readonly SemaphoreSlim playbackGate = new(1, 1);
    private CancellationTokenSource? preview;
    private Task? previewDrain;
    private CancellationTokenSource? playback;
    private IDisposable? lease;
    private bool closing;
    internal FrameworkElement RootElement => Root;

    internal TheaterWindow(DesktopController controller, string profileDirectory)
    {
        this.controller = controller;
        group = controller.CreateTheaterCastGroup();
        profilePath = Path.Combine(profileDirectory, "theater.json");
        InitializeComponent();
        Title = "MiPlay — 家庭影院";
        SystemBackdrop = new MicaBackdrop();
        var handle = WindowNative.GetWindowHandle(this);
        var area = DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(handle), DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min(920, area.Width - 32);
        var height = Math.Min(920, area.Height - 32);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        AppWindow.Closing += (sender, args) =>
        {
            if (closing) return;
            args.Cancel = true;
            preview?.Cancel();
            sender.Hide();
        };
        group.MembersChanged += OnMembersChanged;
        foreach (var (role, name) in Roles) AddRow(role, name);
        var saved = Load();
        CaptureFormat.SelectedIndex = Enum.IsDefined(saved.CaptureMode) ? (int)saved.CaptureMode : 0;
        Mode.SelectedIndex = saved.SurroundStrength > 0 ? 1 : 0;
        Strength.Value = saved.SurroundStrength > 0 ? saved.SurroundStrength * 100 : 50;
        RefreshChoices(saved.EndpointId, saved.Speakers);
        UpdateControls();
    }

    internal void ShowAndActivate()
    {
        if (playback is null && preview is null)
        {
            try { RefreshChoices(SelectedEndpoint?.Id, CurrentSpeakers()); }
            catch (Exception ex) { ShowError(ex.Message); }
        }
        AppWindow.Show();
        Activate();
    }

    internal async Task CloseAsync()
    {
        closing = true;
        preview?.Cancel();
        group.MembersChanged -= OnMembersChanged;
        try
        {
            await StopAsync();
            await group.DisposeAsync();
        }
        finally { Close(); }
    }

    internal async Task StopAsync()
    {
        preview?.Cancel();
        playback?.Cancel();
        if (previewDrain is { } drain)
        {
            try { await drain; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!closing) ShowError(ex.Message); }
        }
        await playbackGate.WaitAsync();
        try { await group.StopAsync(); }
        finally
        {
            ReleasePlayback();
            playbackGate.Release();
        }
    }

    private TheaterCaptureEndpoint? SelectedEndpoint => Endpoint.SelectedItem as TheaterCaptureEndpoint;
    private float SurroundStrength => Mode.SelectedIndex == 1 ? (float)(Strength.Value / 100) : 0;

    private void AddRow(TheaterSpeakerRole role, string name)
    {
        var picker = new ComboBox { Header = name, DisplayMemberPath = nameof(SpeakerChoice.DisplayName),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var volume = new NumberBox { Header = "音量 %", Minimum = 0, Maximum = 100, Value = 25, SmallChange = 1 };
        var delay = new NumberBox { Header = "延迟 ms", Minimum = 0, Maximum = 2000, Value = 1000, SmallChange = 1 };
        var test = new Button { Content = "试听", VerticalAlignment = VerticalAlignment.Bottom };
        var apply = new Button { Content = "应用", VerticalAlignment = VerticalAlignment.Bottom, IsEnabled = false };
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var _ in new[] { volume, delay })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(94) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement[] controls = [picker, volume, delay, test, apply];
        for (int i = 0; i < controls.Length; i++)
        {
            Grid.SetColumn(controls[i], i);
            grid.Children.Add(controls[i]);
        }
        var content = new StackPanel { Spacing = 4, Children = { grid, state } };
        SpeakerRows.Children.Add(content);
        var row = new SpeakerRow(role, picker, volume, delay, test, apply, state);
        rows.Add(row);
        test.Click += async (_, _) => await RunAsync(async () =>
        {
            if (playback is null) await TestSpeakerAsync(row);
            else if (GetAssignment(row) is { } assignment) await group.RetryMemberAsync(assignment.SpeakerId);
        });
        apply.Click += async (_, _) => await RunAsync(async () =>
        {
            if (GetAssignment(row) is not { } assignment) return;
            await group.SetDelayAsync(assignment.SpeakerId, assignment.DelayMilliseconds);
            await group.SetVolumeAsync(assignment.SpeakerId, assignment.Volume!.Value);
            SaveProfile();
        });
    }

    private void RefreshChoices(string? endpointId, IReadOnlyList<SavedSpeaker> saved)
    {
        var endpoints = WindowsTheaterCapture.GetEndpoints();
        Endpoint.ItemsSource = endpoints;
        Endpoint.SelectedItem = endpoints.FirstOrDefault(endpoint => endpoint.Id == endpointId);

        var online = controller.GetOnlineTheaterSpeakers().OrderBy(speaker => speaker.Name).ToArray();
        foreach (var row in rows)
        {
            var previous = saved.FirstOrDefault(speaker => speaker.Assignment.Role == row.Role);
            var choices = new List<SpeakerChoice> { new(null, "未分配") };
            choices.AddRange(online.Select(speaker => new SpeakerChoice(speaker.Id, speaker.Name)));
            if (previous is not null && choices.All(choice => choice.Id != previous.Assignment.SpeakerId))
                choices.Add(new(previous.Assignment.SpeakerId, previous.Name, Online: false));
            row.Picker.ItemsSource = choices;
            row.Picker.SelectedItem = choices.FirstOrDefault(choice => choice.Id == previous?.Assignment.SpeakerId) ?? choices[0];
            row.Delay.Value = previous?.Assignment.DelayMilliseconds ?? 1000;
            row.Volume.Value = previous?.Assignment.Volume ?? 25;
        }
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Strength is not null) Strength.IsEnabled = playback is null && preview is null && Mode.SelectedIndex == 1;
    }
    private async void OnRefresh(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        await controller.RefreshAsync();
        RefreshChoices(SelectedEndpoint?.Id, CurrentSpeakers());
    });
    private void OnSave(object sender, RoutedEventArgs args)
    {
        try { SaveProfile(); Status.Text = "已保存配置"; }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private async void OnStart(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        var endpoint = SelectedEndpoint ?? throw new InvalidOperationException("请选择虚拟声卡的录音端。");
        var assignments = CurrentSpeakers().Select(speaker => speaker.Assignment).ToArray();
        SaveProfile();
        await StartAsync(WindowsTheaterCapture.ReadAsync(endpoint.Id, SurroundStrength, OnReading,
            (TheaterCaptureMode)CaptureFormat.SelectedIndex), assignments);
    });
    private async void OnStop(object sender, RoutedEventArgs args) => await RunAsync(StopAsync);
    private async void OnMeter(object sender, RoutedEventArgs args)
    {
        if (preview is not null) { preview.Cancel(); return; }
        await RunAsync(async () =>
        {
            var endpoint = SelectedEndpoint ?? throw new InvalidOperationException("请选择虚拟声卡的录音端。");
            using var cancellation = new CancellationTokenSource();
            preview = cancellation;
            UpdateControls();
            try
            {
                previewDrain = DrainPreviewAsync(endpoint.Id, (TheaterCaptureMode)CaptureFormat.SelectedIndex, cancellation.Token);
                await previewDrain;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                preview = null;
                previewDrain = null;
                if (!closing) UpdateControls();
            }
        });
    }

    private async Task DrainPreviewAsync(string endpointId, TheaterCaptureMode mode, CancellationToken token)
    {
        await foreach (var _ in WindowsTheaterCapture.ReadAsync(endpointId, 0, OnReading, mode, token)
            .ConfigureAwait(false)) { }
    }

    private async Task StartAsync(IAsyncEnumerable<TheaterAudioBlock> audio, IReadOnlyList<TheaterSpeakerAssignment> assignments)
    {
        await playbackGate.WaitAsync();
        try
        {
            if (closing || preview is not null) throw new InvalidOperationException("请先结束录音端检测。");
            if (playback is not null) throw new InvalidOperationException("家庭影院已在播放。");
            lease = controller.BeginTheaterPlayback();
            playback = new();
            UpdateControls();
            try
            {
                await group.StartAsync(audio, assignments, controller.GetOnlineTheaterSpeakers(),
                    controller.Snapshot.AudioBitRate, playback.Token);
            }
            catch
            {
                try { await group.StopAsync(); }
                finally { ReleasePlayback(); }
                throw;
            }
        }
        finally { playbackGate.Release(); }
    }

    private void ReleasePlayback()
    {
        playback?.Dispose();
        playback = null;
        lease?.Dispose();
        lease = null;
        if (!closing) UpdateControls();
    }

    private async Task TestSpeakerAsync(SpeakerRow row)
    {
        var assignment = GetAssignment(row) ?? throw new InvalidOperationException("请先给该位置分配音箱。");
        await StartAsync(TestTone(), [assignment with { Volume = null }]);
        var token = playback?.Token ?? new CancellationToken(true);
        try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
        finally { await StopAsync(); }
    }

    private static async IAsyncEnumerable<TheaterAudioBlock> TestTone(
        [EnumeratorCancellation] CancellationToken token = default)
    {
        TheaterChannel[] channels = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight,
            TheaterChannel.FrontCenter, TheaterChannel.LowFrequency, TheaterChannel.BackCenter,
            TheaterChannel.SideLeft, TheaterChannel.SideRight];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        long first = 0;
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            var data = new float[960 * channels.Length];
            for (int frame = 0; frame < 960; frame++)
            {
                var cursor = (first + frame) % 48_000;
                if (cursor >= 17_280) continue;
                var envelope = Math.Min(1, Math.Min(cursor, 17_280 - cursor) / 480f);
                for (int channel = 0; channel < channels.Length; channel++)
                {
                    var hz = channels[channel] == TheaterChannel.LowFrequency ? 70 : 440;
                    data[frame * channels.Length + channel] = .05f * envelope * MathF.Sin((float)(hz * Math.Tau * cursor / 48_000));
                }
            }
            yield return new(first, channels, data);
            first += 960;
        }
    }

    private void OnReading(TheaterCaptureReading reading) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closing || (preview is null && playback is null)) return;
        InputFormat.Text = $"{reading.Channels.Count} 声道 · {reading.SampleRate:N0} Hz · {reading.BitDepth} 位 · 0x{reading.ChannelMask:X}";
        ChannelLevels.Text = string.Join("    ", reading.Channels.Zip(reading.Peaks,
            (channel, peak) => $"{ChannelName(channel)} {(peak > .0001f ? $"{20 * Math.Log10(peak):F0} dBFS" : "—")}"));
        CaptureDetails.Text = $"采集断续 {reading.Discontinuities} · 超满幅样本 {reading.ClippedSamples} · 处理峰值 {reading.MaximumProcessingMilliseconds:F2} ms";
    });

    private static string ChannelName(TheaterChannel channel) => channel switch
    {
        TheaterChannel.FrontLeft => "左前", TheaterChannel.FrontRight => "右前",
        TheaterChannel.FrontCenter => "中置", TheaterChannel.LowFrequency => "低频",
        TheaterChannel.BackLeft => "左后", TheaterChannel.BackRight => "右后",
        TheaterChannel.SideLeft => "左环绕", TheaterChannel.SideRight => "右环绕", _ => "后方"
    };

    private void OnMembersChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closing || playback is null) return;
        var members = group.Members;
        foreach (var row in rows)
        {
            var member = members.FirstOrDefault(member => member.Assignment.Role == row.Role);
            row.State.Text = member?.Status.Message ?? "";
            row.Test.Content = "补连";
            row.Test.IsEnabled = member?.Status.State is DesktopCastState.Error or DesktopCastState.Idle;
            row.Apply.IsEnabled = member is not null;
        }
        Status.Text = $"{members.Count(member => member.Status.State == DesktopCastState.Casting)} / {members.Count} 台音箱正在播放";
    });

    private void UpdateControls()
    {
        var idle = playback is null && preview is null;
        Endpoint.IsEnabled = CaptureFormat.IsEnabled = Mode.IsEnabled = Refresh.IsEnabled = Start.IsEnabled = idle;
        Strength.IsEnabled = idle && Mode.SelectedIndex == 1;
        Meter.Content = preview is null ? "检测录音端" : "停止检测";
        Meter.IsEnabled = playback is null;
        Stop.IsEnabled = playback is not null;
        foreach (var row in rows)
        {
            row.Picker.IsEnabled = row.Test.IsEnabled = idle;
            row.Test.Content = idle ? "试听" : "补连";
            row.Apply.IsEnabled = false;
            if (idle) row.State.Text = "";
        }
        if (idle) Status.Text = "";
    }

    private async Task RunAsync(Func<Task> operation)
    {
        Error.IsOpen = false;
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closing) ShowError(ex.Message); }
    }

    private void ShowError(string message) { Error.Message = message; Error.IsOpen = true; }

    private static TheaterSpeakerAssignment? GetAssignment(SpeakerRow row) =>
        row.Picker.SelectedItem is SpeakerChoice { Id: { } id }
            ? new(id, row.Role, int.CreateSaturating(double.IsFinite(row.Delay.Value) ? row.Delay.Value : 1000),
                int.CreateSaturating(double.IsFinite(row.Volume.Value) ? row.Volume.Value : 25))
            : null;

    private SavedSpeaker[] CurrentSpeakers() => rows.Select(row => (Row: row, Assignment: GetAssignment(row)))
        .Where(item => item.Assignment is not null)
        .Select(item => new SavedSpeaker(item.Assignment!, ((SpeakerChoice)item.Row.Picker.SelectedItem).Name)).ToArray();

    private void SaveProfile()
    {
        var temporary = profilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new TheaterProfile(SelectedEndpoint?.Id,
            SurroundStrength, CurrentSpeakers(), (TheaterCaptureMode)CaptureFormat.SelectedIndex)));
        File.Move(temporary, profilePath, true);
    }

    private TheaterProfile Load()
    {
        try { return JsonSerializer.Deserialize<TheaterProfile>(File.ReadAllText(profilePath)) ?? new(null, 0, []); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(null, 0, []); }
    }

    public sealed record SpeakerChoice(string? Id, string Name, bool Online = true)
    {
        public string DisplayName => Online ? Name : $"离线 · {Name}";
    }
    private sealed record SpeakerRow(TheaterSpeakerRole Role, ComboBox Picker, NumberBox Volume, NumberBox Delay,
        Button Test, Button Apply, TextBlock State);
    private sealed record SavedSpeaker(TheaterSpeakerAssignment Assignment, string Name);
    private sealed record TheaterProfile(string? EndpointId, float SurroundStrength, SavedSpeaker[] Speakers,
        TheaterCaptureMode CaptureMode = TheaterCaptureMode.EndpointFormat);
}
