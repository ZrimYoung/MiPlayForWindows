using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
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
        foreach (var output in saved.Where(output => output.DeviceKey is not null)) AddOutputRow(false, output);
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
        var row = new OutputRow(local, previous);
        if (local) LocalRows.Children.Add(row.Card);
        else
        {
            networkRows.Add(row);
            SpeakerRows.Children.Add(row.Card);
            row.AcceptDeviceChange = candidate =>
            {
                if (CanUseChoice(candidate, row)) return true;
                ShowError($"「{candidate.Name}」已分配给另一个输出。");
                return false;
            };
        }

        row.Dashboard.AdjustDelay = value => SetDashboardDelay(row, value);
        row.Changed += RefreshRoutingPresentation;
        row.Remove.Click += (_, _) =>
        {
            networkRows.Remove(row);
            SpeakerRows.Children.Remove(row.Card);
            RefreshRoutingPresentation();
        };
        row.Audition.Click += async (_, _) => await RunAsync(() => TestOutputAsync(row));
        row.Retry.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!activeRoutes.TryGetValue(row, out var route)) return;
            foreach (var id in route.SpeakerIds)
                if (group.Members.Any(member => member.Assignment.SpeakerId == id &&
                    member.Status.State is DesktopCastState.Error or DesktopCastState.Idle))
                    await group.RetryMemberAsync(id);
        });
        row.Delay.ValueChanged += (_, _) => { ApplyDelay(row); RefreshRoutingPresentation(); };
        row.Volume.ValueChanged += (_, _) => { ApplyVolume(row); RefreshDraft(); };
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
        Endpoint.SelectedItem = endpoints.FirstOrDefault(endpoint => string.Equals(endpoint.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        UpdateCaptureFormatLabels();
        if (localRow is not null)
        {
            var localChoices = WindowsTheaterLocalOutput.GetPlaybackEndpoints()
                .Select(device => new OutputChoice(device.Id, device.Name, true, []));
            SetChoices(localRow, localChoices);
        }

        RefreshNetworkChoices();
    }

    private void RefreshNetworkChoices()
    {
        var choices = GetNetworkChoices();
        foreach (var row in networkRows) SetChoices(row, choices);
        RefreshRoutingPresentation();
    }

    private List<OutputChoice> GetNetworkChoices()
    {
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
            var members = new List<OutputMember>(2);
            if (left is not null) members.Add(new(left.Id, Right: false, left.Online, left.Name));
            if (right is not null) members.Add(new(right.Id, Right: true, right.Online, right.Name));
            choices.Add(new("group:" + grouped.Key, name, members.Any(member => member.Online),
                members.ToArray(), StereoPair: true));
        }
        choices.AddRange(cards.Where(card => string.IsNullOrWhiteSpace(card.GroupId) ||
                 networkRows.Any(row => row.SavedDeviceKey == "speaker:" + card.Id))
            .Select(card => new OutputChoice("speaker:" + card.Id, card.Name, card.Online, [new(card.Id, Right: false, card.Online, card.Name)])));
        return choices;
    }

    private static void SetChoices(OutputRow row, IEnumerable<OutputChoice> available)
    {
        var choices = available.OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (row.SavedDeviceKey is { } saved && choices.All(choice => choice.Key != saved))
            choices.Add(new(saved, row.SavedName, false, []));
        row.Device.ItemsSource = choices;
        row.Device.SelectedItem = choices.FirstOrDefault(choice => choice.Key == row.SavedDeviceKey);
    }

    private void OnAddOutput(object sender, RoutedEventArgs args)
    {
        try
        {
            var items = new MenuFlyout();
            foreach (var choice in GetNetworkChoices().Where(CanAddChoice)
                .OrderByDescending(choice => choice.Online).ThenBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var device = new MenuFlyoutSubItem { Text = choice.DisplayName };
                var front = new MenuFlyoutItem { Text = "设为前置" };
                var rear = new MenuFlyoutItem { Text = "设为后置" };
                front.Click += (_, _) => AddSelectedOutput(choice.Key!, rear: false);
                rear.Click += (_, _) => AddSelectedOutput(choice.Key!, rear: true);
                device.Items.Add(front);
                device.Items.Add(rear);
                items.Items.Add(device);
            }
            if (items.Items.Count == 0)
                items.Items.Add(new MenuFlyoutItem { Text = "暂无可添加的音响", IsEnabled = false });
            items.ShowAt((FrameworkElement)sender);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    internal IReadOnlyList<OutputChoice> NetworkOutputChoices => GetNetworkChoices();

    private void AddSelectedOutput(string key, bool rear)
    {
        Error.IsOpen = false;
        try
        {
            if (!AddNetworkOutput(key, rear)) ShowError("这台音响已添加或当前不可用。");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    internal bool AddNetworkOutput(string key, bool rear)
    {
        var choices = GetNetworkChoices();
        var choice = choices.FirstOrDefault(choice => choice.Key == key);
        if (choice is null || !CanAddChoice(choice)) return false;
        var row = AddOutputRow(false, new(choice.Key, choice.Name, rear ? RearMix() : FrontMix(), 1000, 25));
        SetChoices(row, choices);
        RefreshRoutingPresentation();
        return true;
    }

    private bool CanAddChoice(OutputChoice choice) => CanUseChoice(choice, ownRow: null);

    private bool CanUseChoice(OutputChoice choice, OutputRow? ownRow)
    {
        var speakerIds = choice.Members.Select(member => member.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in networkRows)
        {
            if (row == ownRow) continue;
            if (row.SavedDeviceKey == choice.Key || row.Choice?.Members.Any(member => speakerIds.Contains(member.Id)) == true)
                return false;
        }
        return true;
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
            var available = device.Members.Where(member => online.Contains(member.Id)).ToArray();
            if (available.Length == 0)
            {
                if (row == audition) throw new InvalidOperationException($"等待「{device.Name}」上线后再试听。");
                continue;
            }
            var mix = row == audition ? auditionMix! : row.GetMix();
            if (mix.Left.Count == 0 && mix.Right.Count == 0)
            {
                if (row == audition) ValidateMix(mix, device.Name);
                continue;
            }
            if (device.StereoPair)
            {
                var configured = available.Where(member => (member.Right ? mix.Right : mix.Left).Count > 0).ToArray();
                if (configured.Length == 0)
                {
                    if (row == audition) throw new InvalidOperationException($"「{device.Name}」要试听的一侧未连接。");
                    continue;
                }
                if (row == audition) available = configured;
            }
            rowIds.Add(row, available.Select(member => member.Id).ToArray());
            foreach (var member in available)
            {
                string id = member.Id;
                if (!used.Add(id)) throw new InvalidOperationException($"「{device.Name}」和另一个输出使用了同一台音响。");
                var output = device.StereoPair ? PairMix(mix, member.Right) : mix;
                assignments.Add(new(id, TheaterSpeakerRole.FrontLeft, row.EffectiveDelay(controller.Synchronization, MiPlay.Desktop.OutputSynchronization.SpeakerKey(id)),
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

    private void UpdateSynchronizationDelays()
    {
        var profile = controller.Synchronization;
        foreach (var row in networkRows.Concat(localRow is { } local ? [local] : Array.Empty<OutputRow>()))
        {
            row.Delay.Visibility = Visibility.Visible;
            row.SynchronizationHint.Visibility = Visibility.Collapsed;
            row.Delay.IsEnabled = (playback is null && audition is null) || activeRoutes.ContainsKey(row) ||
                (row.Local && playback is not null && LocalEnabled.IsOn);
            if (row.Choice is not { Key: { } key } choice) continue;
            var keys = row.Local ? new[] { MiPlay.Desktop.OutputSynchronization.LocalKey(key) }
                : choice.Members.Select(member => MiPlay.Desktop.OutputSynchronization.SpeakerKey(member.Id)).ToArray();
            var calibrated = keys.Any(id => profile.Corrections?.ContainsKey(id) == true);
            row.Delay.Visibility = calibrated ? Visibility.Collapsed : Visibility.Visible;
            row.SynchronizationHint.Visibility = calibrated ? Visibility.Visible : Visibility.Collapsed;
            row.SynchronizationHint.Text = calibrated ? "音响同步 · " + string.Join(" / ", keys.Select(id => row.EffectiveDelay(profile, id))) + " ms（可在影院列表微调）" : "";
            if (calibrated) row.Delay.IsEnabled = false;
        }
    }

    private TheaterProfile CurrentProfile() => new(SelectedEndpoint?.Id ?? preferredEndpointId, SurroundStrength,
        (TheaterCaptureMode)CaptureFormat.SelectedIndex, networkRows.Select(row => row.ToSettings()).ToArray(),
        LocalEnabled.IsOn, localRow?.ToSettings(), SurroundMode: SurroundMode, DetectionMode: DetectionMode);

    private void SaveProfile()
    {
        var settings = CurrentProfile();
        WriteProfile(settings);
        RefreshRoutingPresentation();
    }

    private void WriteProfile(TheaterProfile settings)
    {
        var temporary = profilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
        File.Move(temporary, profilePath, true);
        RememberApplied(settings);
    }

    private TheaterProfile? Load()
    {
        try { return JsonSerializer.Deserialize<TheaterProfile>(File.ReadAllText(profilePath)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public sealed record OutputMember(string Id, bool Right, bool Online, string? Name = null);

    public sealed record OutputChoice(string? Key, string Name, bool Online, OutputMember[] Members, bool StereoPair = false)
    {
        public string[] SpeakerIds => Members.Select(member => member.Id).ToArray();
        public string DisplayName => !Online ? $"离线 · {Name}" : StereoPair ? $"{Name} · 立体声组合" : Name;
    }

    private sealed record OutputSettings(string? DeviceKey, string Name, TheaterStereoMix? Mix, int DelayMilliseconds, int Volume, int DelayTrim = 0);
    private sealed record SavedSpeaker(TheaterSpeakerAssignment Assignment, string Name);
    private sealed record TheaterProfile(string? EndpointId = null, float SurroundStrength = 0,
        TheaterCaptureMode CaptureMode = TheaterCaptureMode.EndpointFormat, OutputSettings[]? Outputs = null,
        bool LocalEnabled = false, OutputSettings? Local = null, SavedSpeaker[]? Speakers = null,
        TheaterSurroundMode? SurroundMode = null, TheaterDetectionMode DetectionMode = TheaterDetectionMode.TrackStart);

    private sealed class OutputRow
    {
        private readonly ChannelPicker left = new("左声道");
        private readonly ChannelPicker right = new("右声道");
        private readonly TextBlock title = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap };
        private readonly Button presetFront = new() { Content = "前置预设" };
        private readonly Button presetRear = new() { Content = "后置预设" };
        private readonly ToggleButton settings = new() { Content = "自定义" };
        private bool editable = true;
        private bool defaultDownmix;

        internal event Action? Changed;
        internal Func<OutputChoice, bool>? AcceptDeviceChange { get; set; }

        internal CinemaOutputRow Dashboard { get; } = new();
        internal int DelayTrim { get; set; }
        internal int EffectiveDelay(MiPlay.Desktop.OutputSynchronization profile, string key) =>
            Math.Clamp(profile.Resolve(key, DelayMilliseconds) + DelayTrim, 0, 2000);
        internal bool Local { get; }
        internal Border Card { get; }
        internal ComboBox Device { get; }
        internal NumberBox Delay { get; }
        internal NumberBox Volume { get; }
        internal Button Audition { get; } = new() { Content = "试听" };
        internal Button Retry { get; } = new() { Content = "补连", Visibility = Visibility.Collapsed };
        internal Button Remove { get; } = new() { Content = "移除" };
        internal TextBlock State { get; } = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        internal TextBlock SynchronizationHint { get; } = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        internal string? SavedDeviceKey { get; set; }
        internal string SavedName { get; set; } = "";
        internal OutputChoice? Choice => Device.SelectedItem as OutputChoice;
        internal int DelayMilliseconds => double.IsFinite(Delay.Value) ? (int)Math.Clamp(Delay.Value, 0, 2000) : 1000;
        internal int VolumePercent => double.IsFinite(Volume.Value) ? (int)Math.Clamp(Volume.Value, 0, 100) : 25;
        internal bool HasDevice => Choice?.Key is not null;
        internal bool CanAudition => CanAuditionSide(right: false) || CanAuditionSide(right: true);

        internal OutputRow(bool local, OutputSettings previous)
        {
            Local = local;
            DelayTrim = Math.Clamp(previous.DelayTrim, -2000, 2000);
            SavedDeviceKey = previous.DeviceKey;
            SavedName = previous.Name;
            Device = new()
            {
                Header = local ? "电脑播放设备" : "音响或立体声组合", DisplayMemberPath = nameof(OutputChoice.DisplayName),
                HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "选择播放设备"
            };
            Volume = new()
            {
                Header = "音量 %", Minimum = 0, Maximum = 100, Value = Math.Clamp(previous.Volume, 0, 100),
                SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
            };
            Delay = new()
            {
                Header = "基础延迟 (ms)", Minimum = 0, Maximum = 2000, Value = Math.Clamp(previous.DelayMilliseconds, 0, 2000),
                SmallChange = 1, LargeChange = 10, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
            };
            if (Application.Current.Resources.TryGetValue("BodyStrongTextBlockStyle", out var style) && style is Style bodyStrong)
                title.Style = bodyStrong;
            if (Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var secondary) && secondary is Brush textBrush)
                summary.Foreground = textBrush;

            var heading = new Grid { ColumnSpacing = 12 };
            heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Auto) });
            var text = new StackPanel { Spacing = 3, Children = { title, summary, State } };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top,
                Children = { Audition, Retry, settings } };
            Grid.SetColumn(actions, 1);
            heading.Children.Add(text);
            heading.Children.Add(actions);

            var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { presetFront, presetRear } };
            if (!local) presets.Children.Add(Remove);
            var details = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed,
                Children = { Device, presets, Pair(left.Control, right.Control), Pair(Volume, Delay), SynchronizationHint } };
            settings.Checked += (_, _) => details.Visibility = Visibility.Visible;
            settings.Unchecked += (_, _) => details.Visibility = Visibility.Collapsed;
            Card = new()
            {
                Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
                Background = Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var brush)
                    ? brush as Brush : null,
                Child = new StackPanel { Spacing = 10, Children = { heading, details } }
            };

            SetMix(previous.Mix ?? new([], []));
            left.Changed += () => { defaultDownmix = false; OnChanged(); };
            right.Changed += () => { defaultDownmix = false; OnChanged(); };
            presetFront.Click += (_, _) => SetMix(FrontMix());
            presetRear.Click += (_, _) => SetMix(RearMix());
            Device.SelectionChanged += (_, _) =>
            {
                if (Choice is not { } choice) return;
                if (choice.Key != SavedDeviceKey && AcceptDeviceChange?.Invoke(choice) == false)
                {
                    Device.SelectedItem = Device.Items.OfType<OutputChoice>().FirstOrDefault(current => current.Key == SavedDeviceKey);
                    return;
                }
                SavedDeviceKey = choice.Key;
                SavedName = choice.Name;
                OnChanged();
            };
        }

        internal void SetMix(TheaterStereoMix mix)
        {
            left.Set(mix.Left);
            right.Set(mix.Right);
            defaultDownmix = mix.IsDownmix;
            OnChanged();
        }

        internal TheaterStereoMix GetMix() => defaultDownmix ? TheaterStereoMix.DefaultStereo : new(left.Get(), right.Get());
        internal OutputSettings ToSettings() => new(SavedDeviceKey, SavedName, GetMix(), DelayMilliseconds, VolumePercent, DelayTrim);

        internal bool CanAuditionSide(bool right)
        {
            if (Choice is not { Key: not null, Online: true } choice) return false;
            var mix = GetMix();
            if ((right ? mix.Right : mix.Left).Count == 0) return false;
            return !choice.StereoPair || choice.Members.Any(member => member.Online && member.Right == right);
        }

        internal string? GetMissingSides(IReadOnlyCollection<string> activeSpeakerIds)
        {
            if (Choice is not { StereoPair: true } choice) return null;
            var missingLeft = !choice.Members.Any(member => !member.Right && activeSpeakerIds.Contains(member.Id, StringComparer.OrdinalIgnoreCase));
            var missingRight = !choice.Members.Any(member => member.Right && activeSpeakerIds.Contains(member.Id, StringComparer.OrdinalIgnoreCase));
            if (missingLeft && missingRight) return "左右音响未连接";
            return missingLeft ? "左音响未连接" : missingRight ? "右音响未连接" : null;
        }

        private void OnChanged()
        {
            title.Text = Choice?.Name ?? (SavedName.Length > 0 ? SavedName : Local ? "选择电脑播放设备" : "选择音响");
            summary.Text = $"左 · {left.Summary}   右 · {right.Summary}";
            AutomationProperties.SetName(settings, $"设置 {title.Text}");
            AutomationProperties.SetName(Audition, $"试听 {title.Text}");
            AutomationProperties.SetName(Retry, $"补连 {title.Text}");
            AutomationProperties.SetName(Remove, $"移除 {title.Text}");
            Audition.IsEnabled = editable && CanAudition;
            if (editable) UpdateIdleStatus();
            Changed?.Invoke();
        }

        internal void UpdateControls(bool editable, bool adjustable)
        {
            this.editable = editable;
            Device.IsEnabled = left.Control.IsEnabled = right.Control.IsEnabled = editable;
            presetFront.IsEnabled = presetRear.IsEnabled = Remove.IsEnabled = editable;
            Audition.IsEnabled = editable && CanAudition;
            Delay.IsEnabled = Volume.IsEnabled = editable || adjustable;
            if (editable) UpdateIdleStatus();
        }

        private void UpdateIdleStatus()
        {
            var message = GetUnavailableReason();
            if (message is null && Choice is { StereoPair: true } choice)
                message = GetMissingSides(choice.Members.Where(member => member.Online).Select(member => member.Id).ToArray());
            State.Text = message ?? "";
            State.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
            Retry.Visibility = Visibility.Collapsed;
        }

        internal void ShowOffline()
        {
            State.Text = $"{GetUnavailableReason() ?? "音响未连接"}，本次未投放";
            State.Visibility = Visibility.Visible;
        }

        private string? GetUnavailableReason()
        {
            if (Choice is not { } choice) return null;
            if (!choice.Online) return "音响离线";
            var mix = GetMix();
            if (mix.Left.Count == 0 && mix.Right.Count == 0) return "未分配声道";
            return CanAudition ? null : "在线一侧未分配声道";
        }
    }

    private sealed class ChannelPicker
    {
        private readonly Dictionary<TheaterChannel, CheckBox> boxes = [];
        private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap };
        private bool setting;
        internal DropDownButton Control { get; }
        internal string Summary => summary.Text;
        internal event Action? Changed;

        internal ChannelPicker(string title)
        {
            var list = new StackPanel { Spacing = 4, MinWidth = 170 };
            foreach (var channel in TheaterAudioBlock.Surround71Layout)
            {
                var box = new CheckBox { Content = ChannelName(channel) };
                boxes.Add(channel, box);
                box.Checked += (_, _) => OnCheckChanged();
                box.Unchecked += (_, _) => OnCheckChanged();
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
            AutomationProperties.SetName(Control, title + "来源，可多选");
            UpdateSummary();
        }

        internal TheaterChannel[] Get() => boxes.Where(entry => entry.Value.IsChecked == true).Select(entry => entry.Key).ToArray();
        internal void Set(IReadOnlyList<TheaterChannel>? channels)
        {
            setting = true;
            try { foreach (var (channel, box) in boxes) box.IsChecked = channels?.Contains(channel) == true; }
            finally { setting = false; }
            UpdateSummary();
        }

        private void OnCheckChanged()
        {
            if (setting) return;
            UpdateSummary();
            Changed?.Invoke();
        }

        private void UpdateSummary()
        {
            var selected = Get();
            summary.Text = selected.Length == 0 ? "静音" : string.Join(" + ", selected.Select(ChannelName));
        }
    }
}
