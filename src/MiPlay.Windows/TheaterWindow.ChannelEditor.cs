using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Core.Audio;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    private sealed record Destination(OutputChoice Device, bool Local)
    {
        public string Label => (Local ? "电脑 · " : "") + Device.DisplayName;
    }

    private static TheaterChannel? Opposite(TheaterChannel channel) => channel switch
    {
        TheaterChannel.FrontLeft => TheaterChannel.FrontRight, TheaterChannel.FrontRight => TheaterChannel.FrontLeft,
        TheaterChannel.BackLeft => TheaterChannel.BackRight, TheaterChannel.BackRight => TheaterChannel.BackLeft,
        TheaterChannel.SideLeft => TheaterChannel.SideRight, TheaterChannel.SideRight => TheaterChannel.SideLeft,
        _ => null
    };

    private OutputRow? FindRow(Destination dest) => dest.Local
        ? localRow?.SavedDeviceKey == dest.Device.Key ? localRow : null
        : networkRows.FirstOrDefault(r => r.SavedDeviceKey == dest.Device.Key);

    private async void EditChannel(TheaterChannel channel) => await RunAsync(async () =>
    {
        if (OtherSession) return;
        var originalSession = playback;
        var choices = GetNetworkChoices().Where(c => CanAddChoice(c) || networkRows.Any(r => r.SavedDeviceKey == c.Key))
            .Select(c => new Destination(c, false)).ToList();
        foreach (var row in networkRows)
            if (row.Choice is { } saved && choices.All(c => c.Device.Key != saved.Key)) choices.Add(new(saved, false));
        if (localRow is not null)
            choices.AddRange(localRow.Device.Items.OfType<OutputChoice>().Select(c => new Destination(c, true)));
        if (choices.Count == 0) { ShowError("尚未发现音响或电脑播放设备。请刷新音响后再试。"); return; }
        var target = new ComboBox { Header = "输出到", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in choices) target.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice });
        var left = new CheckBox { Content = "左输出" };
        var right = new CheckBox { Content = "右输出" };
        var mirror = new CheckBox { Content = Opposite(channel) is { } other ? $"同时添加{ChannelName(other)}到对侧输出" : "",
            Visibility = Opposite(channel) is null ? Visibility.Collapsed : Visibility.Visible };
        var localNote = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var form = new StackPanel { Spacing = 8, Children = { target, Pair(left, right), mirror, localNote } };
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "分配" + ChannelName(channel),
            Content = form, PrimaryButtonText = originalSession is null ? "确定" : "停止影院并分配",
            CloseButtonText = "取消", DefaultButton = originalSession is null ? ContentDialogButton.Primary : ContentDialogButton.Close };
        void SelectTarget()
        {
            if (target.SelectedItem is not ComboBoxItem { Tag: Destination dest }) return;
            var mix = FindRow(dest)?.GetMix();
            var hasLeft = mix?.Left.Contains(channel) == true;
            var hasRight = mix?.Right.Contains(channel) == true;
            var newMapping = !hasLeft && !hasRight;
            left.IsChecked = hasLeft || (newMapping && channel is not (TheaterChannel.FrontRight or TheaterChannel.BackRight or TheaterChannel.SideRight));
            right.IsChecked = hasRight || (newMapping && channel is not (TheaterChannel.FrontLeft or TheaterChannel.BackLeft or TheaterChannel.SideLeft));
            mirror.IsChecked = newMapping && Opposite(channel) is not null;
            localNote.Text = !dest.Local ? "" : LocalEnabled.IsOn && localRow?.SavedDeviceKey != dest.Device.Key
                ? "将把电脑直连输出切换到这台设备。" : !LocalEnabled.IsOn ? "分配后会启用电脑直连输出。" : "";
            localNote.Visibility = localNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        target.SelectionChanged += (_, _) => SelectTarget();
        target.SelectedIndex = Math.Max(0, choices.FindIndex(d => (!d.Local || LocalEnabled.IsOn) &&
            FindRow(d)?.GetMix() is { } m && (m.Left.Contains(channel) || m.Right.Contains(channel))));
        if (await dialog.ShowAsync() != ContentDialogResult.Primary ||
            target.SelectedItem is not ComboBoxItem { Tag: Destination chosen }) return;
        if (OtherSession || playback != originalSession) return;
        if (originalSession is not null) await StopAsync();
        AssignChannel(chosen.Device.Key!, chosen.Local, channel, left.IsChecked == true, right.IsChecked == true, mirror.IsChecked == true);
    });

    internal void AssignChannel(string key, bool local, TheaterChannel channel, bool left, bool right, bool mirror)
    {
        if (playback is not null || audition is not null) return;
        OutputRow row;
        if (local)
        {
            if (localRow is null) return;
            row = localRow;
            var choice = row.Device.Items.OfType<OutputChoice>().FirstOrDefault(c => c.Key == key);
            if (choice is null) throw new InvalidOperationException("电脑播放设备已变更，请重新选择。");
            if (!left && !right && (row.SavedDeviceKey != key || !LocalEnabled.IsOn)) return;
            if (row.SavedDeviceKey != key) row.SetMix(new([], []));
            row.Device.SelectedItem = choice;
            LocalEnabled.IsOn = true;
        }
        else
        {
            var existing = networkRows.FirstOrDefault(r => r.SavedDeviceKey == key);
            if (existing is null)
            {
                if (!left && !right) return;
                var choices = GetNetworkChoices();
                var choice = choices.FirstOrDefault(c => c.Key == key);
                if (choice is null || !CanAddChoice(choice)) throw new InvalidOperationException("音响列表已变更，请重新选择。");
                existing = AddOutputRow(false, new(key, choice.Name, new([], []), 1000, 25));
                SetChoices(existing, choices);
            }
            row = existing;
        }
        var mix = row.GetMix();
        TheaterChannel[] Side(IReadOnlyList<TheaterChannel> original, bool selected, bool oppositeSelected)
        {
            var result = original.ToHashSet();
            if (selected) result.Add(channel); else result.Remove(channel);
            if (mirror && oppositeSelected && Opposite(channel) is { } other) result.Add(other);
            return TheaterAudioBlock.Surround71Layout.Where(result.Contains).ToArray();
        }
        row.SetMix(new(Side(mix.Left, left, right), Side(mix.Right, right, left)));
    }
}
