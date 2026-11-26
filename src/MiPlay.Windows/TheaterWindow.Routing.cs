using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Core.Audio;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    private readonly List<OutputRow> networkRows = [];
    private OutputRow? localRow;

    private static TheaterStereoMix FrontMix() => new(
        new[] { TheaterChannel.FrontLeft, TheaterChannel.FrontCenter },
        new[] { TheaterChannel.FrontRight, TheaterChannel.FrontCenter });

    private static TheaterStereoMix RearMix() => new(
        new[] { TheaterChannel.SideLeft, TheaterChannel.BackLeft },
        new[] { TheaterChannel.SideRight, TheaterChannel.BackRight });

    private void LoadRoutes(TheaterProfile profile)
    {
        localRow = AddOutputRow(true, profile.Local ?? new(null, "", FrontMix(), 1000, 25));
        var saved = profile.Outputs ?? MigrateSpeakerRoles(profile.Speakers);
        if (saved.Length == 0) AddOutputRow(false, new(null, "", FrontMix(), 1000, 25));
        else foreach (var output in saved) AddOutputRow(false, output);
        LocalEnabled.IsOn = profile.LocalEnabled;
        LocalRows.Visibility = LocalEnabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private static OutputSettings[] MigrateSpeakerRoles(SavedSpeaker[]? saved)
    {
        if (saved is null) return [];
        var hasCenter = saved.Any(item => item.Assignment.Role == TheaterSpeakerRole.FrontCenter);
        return saved.Select(item =>
        {
            var assignment = item.Assignment;
            TheaterChannel[] channels = assignment.Role switch
            {
                TheaterSpeakerRole.FrontLeft => hasCenter ? [TheaterChannel.FrontLeft] :
                    [TheaterChannel.FrontLeft, TheaterChannel.FrontCenter],
                TheaterSpeakerRole.FrontRight => hasCenter ? [TheaterChannel.FrontRight] :
                    [TheaterChannel.FrontRight, TheaterChannel.FrontCenter],
                TheaterSpeakerRole.FrontCenter => [TheaterChannel.FrontCenter],
                TheaterSpeakerRole.LowFrequency => [TheaterChannel.LowFrequency],
                TheaterSpeakerRole.SurroundLeft => [TheaterChannel.SideLeft, TheaterChannel.BackLeft],
                TheaterSpeakerRole.SurroundRight => [TheaterChannel.SideRight, TheaterChannel.BackRight],
                TheaterSpeakerRole.SurroundMono => [TheaterChannel.SideLeft, TheaterChannel.SideRight,
                    TheaterChannel.BackLeft, TheaterChannel.BackRight],
                _ => []
            };
            return new OutputSettings("speaker:" + assignment.SpeakerId, item.Name,
                new(channels, channels), assignment.DelayMilliseconds, assignment.Volume ?? 25);
        }).ToArray();
    }

    private OutputRow AddOutputRow(bool local, OutputSettings previous)
    {
        var picker = new ComboBox { Header = local ? "电脑播放设备" : "音响或立体声组合",
            DisplayMemberPath = nameof(OutputChoice.DisplayName), HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "选择播放设备" };
        var left = new ChannelPicker("左声道");
        var right = new ChannelPicker("右声道");
        var volume = new NumberBox { Header = "音量 %", Minimum = 0, Maximum = 100,
            Value = Math.Clamp(previous.Volume, 0, 100), SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var delay = new NumberBox { Header = "延迟 ms", Minimum = 0, Maximum = 2000,
            Value = Math.Clamp(previous.DelayMilliseconds, 0, 2000), SmallChange = 1, LargeChange = 10,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var testLeft = new Button { Content = "试听左" };
        var testRight = new Button { Content = "试听右" };
        var retry = new Button { Content = "补连", Visibility = Visibility.Collapsed };
        var presetFront = new Button { Content = "前置预设" };
        var presetRear = new Button { Content = "后置预设" };
        var remove = new Button { Content = "移除" };
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var settings = new StackPanel { Spacing = 10, Children = { picker, Pair(left.Control, right.Control), Pair(volume, delay) } };
        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { presetFront, presetRear } };
        if (!local) presets.Children.Add(remove);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { testLeft, testRight, retry } };
        settings.Children.Add(presets);
        settings.Children.Add(actions);
        settings.Children.Add(state);
        var card = new Border { Padding = new Thickness(14), CornerRadius = new CornerRadius(8),
            Background = Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var brush)
                ? brush as Microsoft.UI.Xaml.Media.Brush : null,
            Child = settings };
        var row = new OutputRow(local, picker, left, right, delay, volume, presets, testLeft, testRight, retry, state)
        {
            SavedDeviceKey = previous.DeviceKey, SavedName = previous.Name
        };
        row.SetMix(previous.Mix ?? new([], []));
        if (local) LocalRows.Children.Add(card);
        else { networkRows.Add(row); SpeakerRows.Children.Add(card); }

        presetFront.Click += (_, _) => row.SetMix(FrontMix());
        presetRear.Click += (_, _) => row.SetMix(RearMix());
        remove.Click += (_, _) => { networkRows.Remove(row); SpeakerRows.Children.Remove(card); };
        testLeft.Click += async (_, _) => await RunAsync(() => TestOutputAsync(row, true));
        testRight.Click += async (_, _) => await RunAsync(() => TestOutputAsync(row, false));
        retry.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!activeRoutes.TryGetValue(row, out var route)) return;
            foreach (var id in route.SpeakerIds)
                if (group.Members.Any(member => member.Assignment.SpeakerId == id &&
                    member.Status.State is DesktopCastState.Error or DesktopCastState.Idle))
                    await group.RetryMemberAsync(id);
        });
        delay.ValueChanged += (_, _) => ApplyDelay(row);
        volume.ValueChanged += (_, _) => ApplyVolume(row);
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is OutputChoice item)
            {
                row.SavedDeviceKey = item.Key;
                row.SavedName = item.Name;
            }
        };
        return row;
    }

    private static Grid Pair(FrameworkElement left, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private void RefreshChoices(string? endpointId)
    {
        var endpoints = WindowsTheaterCapture.GetEndpoints();
        Endpoint.ItemsSource = endpoints;
        Endpoint.SelectedItem = endpoints.FirstOrDefault(endpoint => endpoint.Id == endpointId);
        if (localRow is not null)
        {
            var localChoices = WindowsTheaterLocalOutput.GetPlaybackEndpoints()
                .Select(device => new OutputChoice(device.Id, device.Name, true, []));
            SetChoices(localRow, localChoices);
        }

        var cards = controller.Snapshot.Speakers;
        var choices = new List<OutputChoice>();
        foreach (var grouped in cards.Where(card => !string.IsNullOrWhiteSpace(card.GroupId))
            .GroupBy(card => card.GroupId, StringComparer.OrdinalIgnoreCase))
        {
            var left = grouped.FirstOrDefault(card => card.Channel == "left");
            var right = grouped.FirstOrDefault(card => card.Channel == "right");
            if (left is null && right is null) continue;
            var name = grouped.FirstOrDefault(card => !string.IsNullOrWhiteSpace(card.GroupName))?.GroupName
                ?? grouped.First().Name;
            choices.Add(new("group:" + grouped.Key, name, left?.Online == true && right?.Online == true,
                left is not null && right is not null ? [left.Id, right.Id] : [], StereoPair: true));
        }
        choices.AddRange(cards.Where(card => string.IsNullOrWhiteSpace(card.GroupId) ||
                 networkRows.Any(row => row.SavedDeviceKey == "speaker:" + card.Id))
            .Select(card => new OutputChoice("speaker:" + card.Id, card.Name, card.Online, [card.Id])));
        foreach (var row in networkRows) SetChoices(row, choices);
    }

    private static void SetChoices(OutputRow row, IEnumerable<OutputChoice> available)
    {
        var choices = available.OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (row.SavedDeviceKey is { } saved && choices.All(choice => choice.Key != saved))
            choices.Add(new(saved, row.SavedName, false, []));
        if (!row.Local) choices.Insert(0, new(null, "未分配", true, []));
        row.Device.ItemsSource = choices;
        row.Device.SelectedItem = choices.FirstOrDefault(choice => choice.Key == row.SavedDeviceKey);
    }

    private void OnAddOutput(object sender, RoutedEventArgs args)
    {
        try
        {
            AddOutputRow(false, new(null, "", networkRows.Count == 0 && !LocalEnabled.IsOn ? FrontMix() : RearMix(), 1000, 25));
            RefreshChoices(SelectedEndpoint?.Id);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private IReadOnlyList<TheaterSpeakerAssignment> BuildAssignments(IEnumerable<OutputRow> rows, OutputRow? audition,
        TheaterStereoMix? auditionMix, out Dictionary<OutputRow, string[]> rowIds)
    {
        var assignments = new List<TheaterSpeakerAssignment>();
        rowIds = [];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var online = controller.GetOnlineTheaterSpeakers().Select(speaker => speaker.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row.Device.SelectedItem is not OutputChoice { Key: not null } device)
            {
                if (row == audition) throw new InvalidOperationException("请先选择要试听的音响。");
                continue;
            }
            if (device.SpeakerIds.Length == 0 || !device.SpeakerIds.All(online.Contains))
            {
                if (row == audition) throw new InvalidOperationException($"等待「{device.Name}」上线后再试听。");
                continue;
            }
            var mix = row == audition ? auditionMix! : row.GetMix();
            ValidateMix(mix, device.Name);
            rowIds.Add(row, device.SpeakerIds);
            for (int i = 0; i < device.SpeakerIds.Length; i++)
            {
                string id = device.SpeakerIds[i];
                if (!used.Add(id)) throw new InvalidOperationException($"「{device.Name}」和另一个输出使用了同一台音响。");
                var channel = i == 0 ? mix.Left : mix.Right;
                var output = device.StereoPair ? new TheaterStereoMix(channel, channel) : mix;
                assignments.Add(new(id, TheaterSpeakerRole.FrontLeft, row.DelayMilliseconds,
                    row == audition ? null : row.VolumePercent, output));
            }
        }
        return assignments;
    }

    private static void ValidateMix(TheaterStereoMix mix, string name)
    {
        if (mix.Left.Count == 0 && mix.Right.Count == 0)
            throw new InvalidOperationException($"请为「{name}」选择至少一路声音。");
    }

    private void SaveProfile()
    {
        var temporary = profilePath + ".tmp";
        var settings = new TheaterProfile(SelectedEndpoint?.Id, SurroundStrength,
            (TheaterCaptureMode)CaptureFormat.SelectedIndex, networkRows.Select(row => row.ToSettings()).ToArray(),
            LocalEnabled.IsOn, localRow?.ToSettings());
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
        File.Move(temporary, profilePath, true);
    }

    private TheaterProfile Load()
    {
        try { return JsonSerializer.Deserialize<TheaterProfile>(File.ReadAllText(profilePath)) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public sealed record OutputChoice(string? Key, string Name, bool Online, string[] SpeakerIds, bool StereoPair = false)
    {
        public string DisplayName => !Online ? $"离线 · {Name}" : StereoPair ? $"{Name} · 立体声组合" : Name;
    }

    private sealed record OutputSettings(string? DeviceKey, string Name, TheaterStereoMix? Mix, int DelayMilliseconds, int Volume);
    private sealed record SavedSpeaker(TheaterSpeakerAssignment Assignment, string Name);
    private sealed record TheaterProfile(string? EndpointId = null, float SurroundStrength = 0,
        TheaterCaptureMode CaptureMode = TheaterCaptureMode.EndpointFormat, OutputSettings[]? Outputs = null,
        bool LocalEnabled = false, OutputSettings? Local = null, SavedSpeaker[]? Speakers = null);

    private sealed class OutputRow(bool local, ComboBox device, ChannelPicker left, ChannelPicker right,
        NumberBox delay, NumberBox volume, StackPanel presets, Button testLeft, Button testRight, Button retry, TextBlock state)
    {
        internal bool Local { get; } = local;
        internal ComboBox Device { get; } = device;
        internal NumberBox Delay { get; } = delay;
        internal NumberBox Volume { get; } = volume;
        internal StackPanel Presets { get; } = presets;
        internal Button TestLeft { get; } = testLeft;
        internal Button TestRight { get; } = testRight;
        internal Button Retry { get; } = retry;
        internal TextBlock State { get; } = state;
        internal string? SavedDeviceKey { get; set; }
        internal string SavedName { get; set; } = "";
        internal int DelayMilliseconds => double.IsFinite(Delay.Value) ? (int)Math.Clamp(Delay.Value, 0, 2000) : 1000;
        internal int VolumePercent => double.IsFinite(Volume.Value) ? (int)Math.Clamp(Volume.Value, 0, 100) : 25;
        internal bool HasDevice => Device.SelectedItem is OutputChoice { Key: not null };
        internal void SetMix(TheaterStereoMix mix) { left.Set(mix.Left); right.Set(mix.Right); }
        internal TheaterStereoMix GetMix() => new(left.Get(), right.Get());
        internal OutputSettings ToSettings() => new(SavedDeviceKey, SavedName, GetMix(), DelayMilliseconds, VolumePercent);

        internal void UpdateControls(bool editable, bool adjustable)
        {
            Device.IsEnabled = left.Control.IsEnabled = right.Control.IsEnabled = editable;
            Presets.IsHitTestVisible = editable;
            foreach (var item in Presets.Children.OfType<Button>()) item.IsEnabled = editable;
            TestLeft.IsEnabled = TestRight.IsEnabled = editable;
            Delay.IsEnabled = Volume.IsEnabled = editable || adjustable;
            if (editable) { State.Visibility = Visibility.Collapsed; Retry.Visibility = Visibility.Collapsed; }
        }

        internal void ShowOffline()
        {
            State.Text = "音响离线，本次未投放";
            State.Visibility = Visibility.Visible;
        }
    }

    private sealed class ChannelPicker
    {
        private readonly Dictionary<TheaterChannel, CheckBox> boxes = [];
        private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap };
        internal DropDownButton Control { get; }

        internal ChannelPicker(string title)
        {
            var list = new StackPanel { Spacing = 4, MinWidth = 170 };
            foreach (var channel in TheaterAudioBlock.Surround71Layout)
            {
                var box = new CheckBox { Content = ChannelName(channel) };
                boxes.Add(channel, box);
                box.Checked += (_, _) => UpdateSummary();
                box.Unchecked += (_, _) => UpdateSummary();
                list.Children.Add(box);
            }
            var label = new TextBlock { Text = title };
            Control = new DropDownButton
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new StackPanel { Spacing = 3, Children = { label, summary } },
                Flyout = new Flyout { Content = list }
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Control, title + "来源，可多选");
            UpdateSummary();
        }

        internal TheaterChannel[] Get() => boxes.Where(entry => entry.Value.IsChecked == true).Select(entry => entry.Key).ToArray();
        internal void Set(IReadOnlyList<TheaterChannel>? channels)
        {
            foreach (var (channel, box) in boxes) box.IsChecked = channels?.Contains(channel) == true;
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            var selected = Get();
            summary.Text = selected.Length == 0 ? "静音" : string.Join(" + ", selected.Select(ChannelName));
        }
    }
}
