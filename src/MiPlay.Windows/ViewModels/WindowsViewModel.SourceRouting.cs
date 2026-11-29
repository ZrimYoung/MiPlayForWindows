using System.Collections.ObjectModel;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Windows.ViewModels;

public sealed partial class WindowsViewModel
{
    private static readonly AudioSourceItem FollowSystemOutput = new("", "跟随系统默认输出");
    private AudioSourceItem selectedDirectOutputDevice = FollowSystemOutput;
    private AudioSourceItem? savedFixedOutputDevice;
    private bool refreshingDirectOutputDevices, canEditChannelRoutes;

    public ObservableCollection<AudioSourceItem> DirectOutputDevices { get; } = [FollowSystemOutput];
    public ObservableCollection<IndependentChannelRouteItem> IndependentChannelRoutes { get; } = [];
    public bool CanChooseDirectOutput => CanChangeAudioSource && !refreshingDirectOutputDevices;
    public bool CanEditChannelRoutes => canEditChannelRoutes;
    public string DirectOutputHint => savedFixedOutputDevice is null
        ? "系统声音跟随 Windows 默认播放设备。选择单个应用时，直接捕获该应用的声音。"
        : $"系统声音固定采集“{savedFixedOutputDevice.DisplayName}”；设备断开时会提示，不会自动改用其它输出。单应用音源优先于此设置。";

    public AudioSourceItem SelectedDirectOutputDevice
    {
        get => selectedDirectOutputDevice;
        set
        {
            if (value is null || !CanChooseDirectOutput || value == selectedDirectOutputDevice) return;
            try { controller.SetFixedOutputDevice(value.Id.Length == 0 ? null : value); }
            catch (Exception exception) { ErrorText = exception.Message; Notify(); }
        }
    }

    public async Task RefreshDirectOutputDevicesAsync()
    {
        if (disposed || refreshingDirectOutputDevices) return;
        refreshingDirectOutputDevices = true;
        Notify(nameof(CanChooseDirectOutput));
        try
        {
            var outputs = await Task.Run(controller.GetDirectOutputDevices);
            if (disposed) return;
            DirectOutputDevices.Clear();
            DirectOutputDevices.Add(FollowSystemOutput);
            foreach (var output in outputs) DirectOutputDevices.Add(output);
            UpdateDirectOutputSelection();
        }
        catch (Exception exception) { if (!disposed) ErrorText = $"无法读取电脑输出设备：{exception.Message}"; }
        finally
        {
            refreshingDirectOutputDevices = false;
            if (!disposed) Notify(nameof(CanChooseDirectOutput));
        }
    }

    // Called at the end of Apply, after the standard source/route state is updated.
    private void ApplySourceRouting(DesktopSnapshot snapshot)
    {
        savedFixedOutputDevice = snapshot.FixedOutputDevice;
        UpdateDirectOutputSelection();
        Notify(nameof(CanChooseDirectOutput));
        Notify(nameof(DirectOutputHint));
        Set(ref canEditChannelRoutes, !snapshot.TheaterActive && snapshot.Speakers.All(s => !s.Selected &&
            s.State is "Idle" or "Error"), nameof(CanEditChannelRoutes));
        var speakers = snapshot.Speakers.Where(s => string.IsNullOrEmpty(s.GroupId)).ToArray();
        var ids = speakers.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var removed in IndependentChannelRoutes.Where(item => !ids.Contains(item.Id)).ToArray())
            IndependentChannelRoutes.Remove(removed);
        foreach (var speaker in speakers)
        {
            var item = IndependentChannelRoutes.FirstOrDefault(row => string.Equals(row.Id, speaker.Id, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new(this, speaker.Id);
                IndependentChannelRoutes.Add(item);
            }
            item.Update(speaker, CanEditChannelRoutes);
        }
    }

    private void UpdateDirectOutputSelection()
    {
        var selected = FollowSystemOutput;
        if (savedFixedOutputDevice is { } output)
        {
            selected = DirectOutputDevices.FirstOrDefault(item => string.Equals(item.Id, output.Id, StringComparison.OrdinalIgnoreCase))
                ?? new(output.Id, $"{output.DisplayName}（未连接）");
            if (!DirectOutputDevices.Contains(selected)) DirectOutputDevices.Add(selected);
        }
        Set(ref selectedDirectOutputDevice, selected, nameof(SelectedDirectOutputDevice));
    }

    internal Task SetIndependentChannelRouteAsync(string id, AudioChannelRoute route) =>
        RunAsync(() => controller.SetChannelRouteAsync(id, route));
}

public sealed class IndependentChannelRouteItem(WindowsViewModel owner, string id) : ObservableModel
{
    private string name = "";
    private int channelRouteIndex;
    private bool canEdit;
    public string Id { get; } = id;
    public string Name => name;
    public bool CanEdit => canEdit;
    public string[] Choices { get; } = ["立体声", "只播放左声道", "只播放右声道"];
    public int ChannelRouteIndex
    {
        get => channelRouteIndex;
        set
        {
            if (!canEdit || value is < 0 or > 2 || channelRouteIndex == value) return;
            _ = owner.SetIndependentChannelRouteAsync(Id, (AudioChannelRoute)value);
        }
    }
    internal void Update(SpeakerCard speaker, bool editable)
    {
        Set(ref name, speaker.Name, nameof(Name));
        Set(ref channelRouteIndex, (int)speaker.ChannelRoute, nameof(ChannelRouteIndex));
        Set(ref canEdit, editable, nameof(CanEdit));
    }
}
